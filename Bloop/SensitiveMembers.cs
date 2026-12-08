using System.Collections.Concurrent;
using System.Reflection;
using System.Text;

namespace Bloop;

// A record's generated ToString prints every member, so a value marked [Sensitive] would
// reach a log through any "{Value}" placeholder. A record with a marked member prints
// through here instead, which masks them:
//
//     protected virtual bool PrintMembers(StringBuilder builder) => SensitiveMembers.Print(this, builder);
//
// declared private, and not virtual, in a sealed record.
public static class SensitiveMembers
{
    public const string Mask = "***";

    private static readonly ConcurrentDictionary<Type, Member[]> Members = new();

    public static bool Print<T>(T value, StringBuilder builder) where T : notnull
    {
        var members = Members.GetOrAdd(typeof(T), Describe);

        for (var i = 0; i < members.Length; i++)
        {
            if (i > 0)
                builder.Append(", ");

            builder.Append(members[i].Name).Append(" = ");
            if (members[i].IsSensitive)
                builder.Append(Mask);
            else
                builder.Append(members[i].Read(value));
        }

        return members.Length > 0;
    }

    // A positional record's parameter marked without "property:" leaves the attribute on
    // the constructor parameter alone, so that counts as marking the property too.
    public static bool IsSensitive(PropertyInfo property) =>
        Attribute.IsDefined(property, typeof(SensitiveAttribute))
        || (property.DeclaringType?.GetConstructors().Any(constructor => constructor.GetParameters().Any(parameter =>
            parameter.Name == property.Name && parameter.IsDefined(typeof(SensitiveAttribute)))) ?? false);

    // The members a record prints: its public instance properties and fields, those of its
    // base types first.
    private static Member[] Describe(Type type)
    {
        var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetMethod is { IsPublic: true } && p.GetIndexParameters().Length == 0)
            .Select(p => (Depth: Depth(p.DeclaringType), Member: new Member(p.Name, p.GetValue, IsSensitive(p))));
        var fields = type.GetFields(BindingFlags.Public | BindingFlags.Instance)
            .Select(f => (Depth: Depth(f.DeclaringType), Member: new Member(f.Name, f.GetValue, IsSensitive: false)));

        return [.. properties.Concat(fields).OrderBy(m => m.Depth).Select(m => m.Member)];
    }

    private static int Depth(Type? type)
    {
        var depth = 0;
        for (; type?.BaseType != null; type = type.BaseType)
            depth++;
        return depth;
    }

    private sealed record Member(string Name, Func<object, object?> Read, bool IsSensitive);
}
