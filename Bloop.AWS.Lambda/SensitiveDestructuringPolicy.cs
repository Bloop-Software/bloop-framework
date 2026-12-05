using Serilog.Core;
using Serilog.Events;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace Bloop.AWS.Lambda;

// Masks members marked [Sensitive] when an object is destructured into a log event.
internal sealed class SensitiveDestructuringPolicy : IDestructuringPolicy
{
    private const string Mask = "***";

    private static readonly ConcurrentDictionary<Type, (PropertyInfo Property, bool IsSensitive)[]?> Cache = new();

    public bool TryDestructure(
        object value, ILogEventPropertyValueFactory propertyValueFactory,
        [NotNullWhen(true)] out LogEventPropertyValue? result)
    {
        var properties = Cache.GetOrAdd(value.GetType(), Describe);
        if (properties == null)
        {
            result = null;
            return false;
        }

        result = new StructureValue(
            properties.Select(p => new LogEventProperty(
                p.Property.Name,
                p.IsSensitive
                    ? new ScalarValue(Mask)
                    : propertyValueFactory.CreatePropertyValue(p.Property.GetValue(value), destructureObjects: true))),
            value.GetType().Name);
        return true;
    }

    private static (PropertyInfo, bool)[]? Describe(Type type)
    {
        var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.GetIndexParameters().Length == 0)
            .Select(p => (p, p.IsDefined(typeof(SensitiveAttribute), inherit: true)))
            .ToArray();

        return properties.Any(p => p.Item2) ? properties : null;
    }
}
