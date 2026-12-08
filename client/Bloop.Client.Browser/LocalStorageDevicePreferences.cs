using System.Runtime.Versioning;

namespace Bloop.Client.Browser;

[SupportedOSPlatform("browser")]
public sealed class LocalStorageDevicePreferences(string prefix) : IDevicePreferences
{
    public string? Get(string key) => BrowserInterop.PreferenceGet(Key(key));

    public void Set(string key, string value) => BrowserInterop.PreferenceSet(Key(key), value);

    public void Remove(string key) => BrowserInterop.PreferenceRemove(Key(key));

    private string Key(string key) => $"{prefix}.{key}";
}
