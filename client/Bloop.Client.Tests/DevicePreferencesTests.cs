using Bloop.Client.Desktop;
using Xunit;

namespace Bloop.Client.Tests;

public sealed class DevicePreferencesTests : IDisposable
{
    public static TheoryData<string> Kinds => new() { "memory", "file" };

    private readonly string _applicationName = $"bloop-tests-{Guid.NewGuid():N}";

    private string ApplicationDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), _applicationName);

    private string PreferencesFile => Path.Combine(ApplicationDirectory, "preferences.json");

    public void Dispose()
    {
        if (Directory.Exists(ApplicationDirectory))
            Directory.Delete(ApplicationDirectory, recursive: true);
    }

    private IDevicePreferences Create(string kind) =>
        kind == "file" ? new FileDevicePreferences(_applicationName) : new InMemoryDevicePreferences();

    [Theory]
    [MemberData(nameof(Kinds))]
    public void SetGetRemove_RoundTrips(string kind)
    {
        var preferences = Create(kind);

        Assert.Null(preferences.Get("colour"));

        preferences.Set("colour", "blue");
        preferences.Set("colour", "grün \U0001F3A8");
        preferences.Set("other/key:with odd chars", "x");

        Assert.Equal("grün \U0001F3A8", preferences.Get("colour"));
        Assert.Equal("x", preferences.Get("other/key:with odd chars"));

        preferences.Remove("colour");
        preferences.Remove("never-set");

        Assert.Null(preferences.Get("colour"));
        Assert.Equal("x", preferences.Get("other/key:with odd chars"));
    }

    [Fact]
    public void FilePreferences_AreKeptAcrossRuns_InTheApplicationsDataFolder()
    {
        new FileDevicePreferences(_applicationName).Set("bloop.theme", "dark");

        Assert.Equal("dark", new FileDevicePreferences(_applicationName).Get("bloop.theme"));
        Assert.Contains("bloop.theme", File.ReadAllText(PreferencesFile));
        Assert.Single(Directory.GetFiles(ApplicationDirectory));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ not json")]
    [InlineData("[1, 2]")]
    public void FilePreferences_DamagedFile_CountsAsNothingChosen_AndIsReplacedOnTheNextChange(string content)
    {
        Directory.CreateDirectory(ApplicationDirectory);
        File.WriteAllText(PreferencesFile, content);

        var preferences = new FileDevicePreferences(_applicationName);
        Assert.Null(preferences.Get("bloop.theme"));

        preferences.Set("bloop.theme", "light");
        Assert.Equal("light", new FileDevicePreferences(_applicationName).Get("bloop.theme"));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Theme_IsStoredByName_AndUnknownValuesFollowTheSystem(string kind)
    {
        var preferences = Create(kind);
        Assert.Equal(ThemeChoice.System, preferences.GetTheme());

        preferences.SetTheme(ThemeChoice.Dark);
        Assert.Equal("dark", preferences.Get(ThemePreferences.Key));
        Assert.Equal(ThemeChoice.Dark, preferences.GetTheme());

        preferences.SetTheme(ThemeChoice.Light);
        Assert.Equal(ThemeChoice.Light, preferences.GetTheme());

        preferences.Set(ThemePreferences.Key, "sepia");
        Assert.Equal(ThemeChoice.System, preferences.GetTheme());
    }
}
