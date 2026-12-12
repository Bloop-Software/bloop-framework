using System.Runtime.Versioning;

namespace Bloop.Client.Browser;

// Copies are kept in IndexedDB, encrypted with the same key the browser holds for secrets.
[SupportedOSPlatform("browser")]
public sealed class BrowserOfflineStore : IOfflineStore
{
    public Task<string?> ReadAsync(string key) => BrowserInterop.OfflineGetAsync(key);

    public Task WriteAsync(string key, string value) => BrowserInterop.OfflineSetAsync(key, value);

    public Task ClearAsync() => BrowserInterop.OfflineClearAsync();
}
