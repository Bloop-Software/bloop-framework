using System.Runtime.Versioning;

namespace Bloop.Client.Browser;

// A browser has no credential store of its own. Values are encrypted with a key the
// browser will not hand to any script, so a copy of the site's storage cannot be opened
// elsewhere, but code running in the page itself could still ask for them.
[SupportedOSPlatform("browser")]
public sealed class BrowserSecureStore : ISecureStore
{
    public Task<string?> GetAsync(string key) => BrowserInterop.SecretGetAsync(key);

    public Task SetAsync(string key, string value) => BrowserInterop.SecretSetAsync(key, value);

    public Task RemoveAsync(string key) => BrowserInterop.SecretRemoveAsync(key);
}
