namespace Bloop.Client;

public enum ThemeChoice
{
    System,
    Light,
    Dark,
}

// Implemented by the UI layer, which owns the theme the app is drawn in.
public interface IThemeApplier
{
    void Apply(ThemeChoice theme);
}

public static class ThemePreferences
{
    public const string Key = "bloop.theme";

    extension(IDevicePreferences preferences)
    {
        // Stored by name, so that reordering the enum cannot change a stored choice.
        // Anything unrecognised means following the system.
        public ThemeChoice GetTheme() => preferences.Get(Key) switch
        {
            "light" => ThemeChoice.Light,
            "dark" => ThemeChoice.Dark,
            _ => ThemeChoice.System,
        };

        public void SetTheme(ThemeChoice theme) => preferences.Set(Key, theme switch
        {
            ThemeChoice.Light => "light",
            ThemeChoice.Dark => "dark",
            _ => "system",
        });
    }
}
