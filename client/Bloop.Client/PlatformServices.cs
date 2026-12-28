namespace Bloop.Client;

// Small secrets kept in the platform's credential store (Keychain, DPAPI, Keystore).
public interface ISecureStore
{
    Task<string?> GetAsync(string key);

    Task SetAsync(string key, string value);

    Task RemoveAsync(string key);
}

// Small settings that belong to the device rather than to an account, such as the chosen
// theme. Values are kept in plain text, so never secrets. Access is synchronous because
// some preferences are needed before the first window is shown. A value that cannot be
// read counts as not set; a change that cannot be kept throws.
public interface IDevicePreferences
{
    string? Get(string key);

    void Set(string key, string value);

    void Remove(string key);
}

// Runs a sign-in or consent flow in the user's own browser and hands back the result.
// The redirect address has to exist before the flow starts, because the server needs
// it to build the provider's authorization address.
public interface IAuthBrowser
{
    Task<IAuthBrowserSession> BeginAsync(CancellationToken cancellationToken = default);
}

public interface IAuthBrowserSession : IAsyncDisposable
{
    string RedirectUri { get; }

    // Opens the address in the browser and completes with the query parameters of the
    // redirect that carries expectedState. Anything else that reaches the redirect
    // address in the meantime is ignored, so another program cannot end the flow.
    Task<IReadOnlyDictionary<string, string>> OpenAndWaitAsync(
        string address, string expectedState, CancellationToken cancellationToken = default);
}

public static class AuthBrowserAddress
{
    // The address comes from the server and is about to be handed to the operating
    // system. Only a web address is acceptable; a file path or another scheme could
    // launch a local program.
    public static Uri Validate(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri)
            || string.IsNullOrEmpty(uri.Host)
            || !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
            throw new InvalidOperationException("The server returned a sign-in address that is not a secure web address");

        return uri;
    }
}

// What the app knows about the device it runs on.
public interface IDeviceInfo
{
    string DeviceName { get; }
}

// Implemented by the UI layer, which owns the window the clipboard belongs to.
public interface IClipboardWriter
{
    Task SetTextAsync(string text);
}

// Implemented by the UI layer: asks the person where to keep a file, then has write fill it.
// The question comes first, while the person's tap still counts, as browsers require.
public interface IFileSaver
{
    bool CanSave { get; }

    // False when the person chose not to save it. A file that write fails to fill is
    // taken away again.
    Task<bool> SaveAsync(string suggestedName, Func<Stream, CancellationToken, Task> write, CancellationToken cancellationToken = default);

    // Lets go of copies kept only to be handed on, such as a file given to the share sheet.
    // What the person saved where they chose stays.
    void ForgetShared()
    {
    }
}

// Implemented by the UI layer: asks the person for a picture of theirs and hands it back
// the right way up, as a PNG or JPEG no wider or taller than maxSide.
public interface IPicturePicker
{
    bool CanPick { get; }

    // Null when the person chose none.
    Task<byte[]?> PickAsync(int maxSide, CancellationToken cancellationToken = default);
}

// A file the person picked, read from where it lies rather than held in memory. Disposing
// it lets go of whatever the picker made for the handing over, such as a copy.
public sealed class PickedFile(
    string name, string? contentType, long length, Func<CancellationToken, Task<Stream>> open, Action? release = null) : IDisposable
{
    public string Name { get; } = name;

    // Null where the platform does not say.
    public string? ContentType { get; } = contentType;

    public long Length { get; } = length;

    public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default) => open(cancellationToken);

    public void Dispose() => release?.Invoke();
}

// Implemented by the UI layer: asks the person for a video of theirs.
public interface IVideoPicker
{
    bool CanPick { get; }

    // Null when the person chose none.
    Task<PickedFile?> PickAsync(CancellationToken cancellationToken = default);
}

// A kind of file a person may be asked for: the ending of its name, with the dot, and the
// type it is sent as.
public sealed record PickableFileType(string Extension, string ContentType);

// Implemented by the UI layer: asks the person for one file of theirs, of one of the kinds
// named. A platform may offer more than was asked for, so what comes back is checked by
// its name all the same.
public interface IFilePicker
{
    bool CanPick { get; }

    // True where this picker also shows the person's photo library, so that photos and
    // videos need no picker of their own beside it.
    bool ReachesPhotos { get; }

    // Null when the person chose none.
    Task<PickedFile?> PickAsync(IReadOnlyList<PickableFileType> types, CancellationToken cancellationToken = default);
}

// Implemented by the UI layer: hands a web address to the system, which opens it in the
// browser or in whichever app takes such addresses. Nothing but a web address is handed
// over, since another kind could start a program on the device.
public interface ILinkOpener
{
    // False when nothing on the device opens it.
    Task<bool> OpenAsync(Uri address);

    static bool IsWebAddress(Uri address) =>
        address.IsAbsoluteUri && (address.Scheme == Uri.UriSchemeHttps || address.Scheme == Uri.UriSchemeHttp);
}

// Implemented by the UI layer: lets the person place a picture of theirs in a circle, moving
// and enlarging it until the part they want shows.
public interface IPictureCropper
{
    // That part as a square picture no wider than maxSide; null when they backed out.
    Task<byte[]?> CropAsync(byte[] picture, int maxSide, CancellationToken cancellationToken = default);
}

// Implemented by the UI layer, with the platform's own picture code.
public interface IPictureCutter
{
    // In pixels, the way up the picture is shown.
    (int Width, int Height) Measure(byte[] picture);

    // The selected square as a JPEG no wider than maxSide.
    byte[] Cut(byte[] picture, PictureSelection selection, int maxSide);
}

// Where the platform runs one copy of the app, a later launch hands its arguments, such
// as a link the operating system opened with the app, to the copy already running.
public interface IActivationSource
{
    // Called on a background thread. The task ends once the app has acted on the
    // arguments, and only then is the launch told they were taken. Arguments that
    // arrived before Listen are handed over at once.
    void Listen(Func<IReadOnlyList<string>, Task> received);
}

// Where the operating system hands the running app a web address the app has claimed,
// such as an Apple universal link, rather than starting it with the address.
public interface IWebLinkSource
{
    // Called on the thread the platform delivers the link on.
    void Listen(Action<string> opened);
}

// Where the app runs in a browser's page: the address the page shows. An app keeps it on
// what is open, so that the address can be copied and the browser's back and forward have
// somewhere to lead.
public interface IAddressBar
{
    // The path the page is at, which starts with a slash.
    string Path { get; }

    // Puts the page at a path of its own site, as a new step in the browser's history or in
    // place of the step it is on. The page is not loaded again.
    void Show(string path, bool replace);

    // Called with the path that the browser's back or forward moved the page to.
    void Listen(Action<string> moved);
}

public sealed class InMemorySecureStore : ISecureStore
{
    private readonly Dictionary<string, string> _values = [];

    public Task<string?> GetAsync(string key) =>
        Task.FromResult(_values.TryGetValue(key, out var value) ? value : null);

    public Task SetAsync(string key, string value)
    {
        _values[key] = value;
        return Task.CompletedTask;
    }

    public Task RemoveAsync(string key)
    {
        _values.Remove(key);
        return Task.CompletedTask;
    }
}

public sealed class InMemoryOfflineStore : IOfflineStore
{
    public Dictionary<string, string> Values { get; } = [];

    public Task<string?> ReadAsync(string key) => Task.FromResult(Values.GetValueOrDefault(key));

    public Task WriteAsync(string key, string value)
    {
        Values[key] = value;
        return Task.CompletedTask;
    }

    public Task ClearAsync()
    {
        Values.Clear();
        return Task.CompletedTask;
    }
}

public sealed class InMemoryDevicePreferences : IDevicePreferences
{
    private readonly Dictionary<string, string> _values = [];

    public string? Get(string key) => _values.GetValueOrDefault(key);

    public void Set(string key, string value) => _values[key] = value;

    public void Remove(string key) => _values.Remove(key);
}
