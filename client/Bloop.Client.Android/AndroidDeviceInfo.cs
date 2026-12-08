using Android.OS;

namespace Bloop.Client.Android;

public sealed class AndroidDeviceInfo : IDeviceInfo
{
    public string DeviceName { get; } = Describe(Build.Manufacturer, Build.Model);

    private static string Describe(string? manufacturer, string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
            return "Android";

        if (string.IsNullOrWhiteSpace(manufacturer) || model.StartsWith(manufacturer, StringComparison.OrdinalIgnoreCase))
            return model;

        return $"{char.ToUpperInvariant(manufacturer[0])}{manufacturer[1..]} {model}";
    }
}
