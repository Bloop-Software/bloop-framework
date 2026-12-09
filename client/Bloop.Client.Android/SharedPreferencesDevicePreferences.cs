using Android.Content;

namespace Bloop.Client.Android;

public sealed class SharedPreferencesDevicePreferences(Context context, string name) : IDevicePreferences
{
    private readonly ISharedPreferences _preferences =
        context.GetSharedPreferences(name, FileCreationMode.Private)
        ?? throw new InvalidOperationException("The app's private preferences are not available");

    public string? Get(string key) => _preferences.GetString(key, null);

    public void Set(string key, string value) => Save(editor => editor.PutString(key, value));

    public void Remove(string key) => Save(editor => editor.Remove(key));

    private void Save(Action<ISharedPreferencesEditor> change)
    {
        var editor = _preferences.Edit()!;
        change(editor);
        if (!editor.Commit())
            throw new IOException("The preference could not be kept");
    }
}
