using System.Text.Json;
using System.Text.Json.Serialization;

namespace Bloop.Client.Desktop;

// Keeps preferences in one JSON file in the same per-user folder as the secure store. The
// file is read once, and each change replaces it in one step, so it is never half-written.
public sealed class FileDevicePreferences(string applicationName) : IDevicePreferences
{
    private readonly string _path = Path.Combine(DesktopSecureStore.DataDirectory(applicationName), "preferences.json");
    private readonly Lock _gate = new();
    private Dictionary<string, string>? _values;

    public string? Get(string key)
    {
        lock (_gate)
            return Values.GetValueOrDefault(key);
    }

    public void Set(string key, string value)
    {
        lock (_gate)
        {
            if (Values.TryGetValue(key, out var current) && current == value)
                return;

            Replace(new Dictionary<string, string>(Values) { [key] = value });
        }
    }

    public void Remove(string key)
    {
        lock (_gate)
        {
            if (!Values.ContainsKey(key))
                return;

            var values = new Dictionary<string, string>(Values);
            values.Remove(key);
            Replace(values);
        }
    }

    private Dictionary<string, string> Values => _values ??= Read();

    private Dictionary<string, string> Read()
    {
        try
        {
            using var stream = File.OpenRead(_path);
            return JsonSerializer.Deserialize(stream, PreferencesJsonContext.Default.DictionaryStringString) ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    // Kept in memory only once written, so that what is read back is what the file holds.
    private void Replace(Dictionary<string, string> values)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = $"{_path}.{Guid.NewGuid():N}.tmp";

        try
        {
            File.WriteAllBytes(
                temporary, JsonSerializer.SerializeToUtf8Bytes(values, PreferencesJsonContext.Default.DictionaryStringString));
            File.Move(temporary, _path, overwrite: true);
            _values = values;
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class PreferencesJsonContext : JsonSerializerContext;
