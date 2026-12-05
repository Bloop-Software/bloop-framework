namespace Bloop.Client;

// Small secrets kept in the platform's credential store (Keychain, DPAPI, Keystore).
public interface ISecureStore
{
    Task<string?> GetAsync(string key);

    Task SetAsync(string key, string value);

    Task RemoveAsync(string key);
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
