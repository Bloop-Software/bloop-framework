using System.Collections;
using System.Globalization;

namespace Bloop.Client.Maui;

// MAUI bindings have no operators, so pages show and hide parts through these.
public abstract class OneWayConverter : IValueConverter
{
    public abstract object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture);

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class IsNullConverter : OneWayConverter
{
    public static readonly IsNullConverter Instance = new();

    public override object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is null || value is string { Length: 0 };
}

public sealed class IsNotNullConverter : OneWayConverter
{
    public static readonly IsNotNullConverter Instance = new();

    public override object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is not (null or string { Length: 0 });
}

public sealed class NotConverter : IValueConverter
{
    public static readonly NotConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;
}

// True for no items: a count of zero, or an empty collection.
public sealed class IsEmptyConverter : OneWayConverter
{
    public static readonly IsEmptyConverter Instance = new();

    public override object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => IsEmpty(value);

    internal static bool IsEmpty(object? value) => value switch
    {
        null => true,
        int count => count == 0,
        ICollection collection => collection.Count == 0,
        IEnumerable items => !items.GetEnumerator().MoveNext(),
        _ => false,
    };
}

public sealed class IsNotEmptyConverter : OneWayConverter
{
    public static readonly IsNotEmptyConverter Instance = new();

    public override object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        !IsEmptyConverter.IsEmpty(value);
}

// Without a usable colour there is none, so that whatever lies beneath shows through.
public sealed class HexColourConverter : OneWayConverter
{
    public static readonly HexColourConverter Instance = new();

    public override object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string text && Color.TryParse(text, out var colour) ? colour : null;
}

// A picture's file, as a view model holds it, for an Image to show.
public sealed class PictureConverter : OneWayConverter
{
    public static readonly PictureConverter Instance = new();

    public override object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is byte[] { Length: > 0 } file ? ImageSource.FromStream(() => new MemoryStream(file)) : null;
}

// Decimal view-model values for controls, such as Stepper, that only take a double.
public sealed class DecimalConverter : IValueConverter
{
    public static readonly DecimalConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        decimal number => (double)number,
        _ => 0d,
    };

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        double number => (decimal)number,
        _ => null,
    };
}
