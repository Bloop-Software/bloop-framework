using Foundation;

namespace Bloop.Client.iOS;

public sealed class UserDefaultsDevicePreferences(string prefix) : IDevicePreferences
{
    private readonly NSUserDefaults _defaults = NSUserDefaults.StandardUserDefaults;

    public string? Get(string key) => _defaults.StringForKey(Key(key));

    public void Set(string key, string value) => _defaults.SetString(value, Key(key));

    public void Remove(string key) => _defaults.RemoveObject(Key(key));

    private string Key(string key) => $"{prefix}.{key}";
}
