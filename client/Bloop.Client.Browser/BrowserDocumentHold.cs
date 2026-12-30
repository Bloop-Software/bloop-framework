using System.Runtime.Versioning;

namespace Bloop.Client.Browser;

// The tabs of a browser share what the site keeps. The first tab to ask holds the name
// until it is closed or reloaded.
[SupportedOSPlatform("browser")]
public sealed class BrowserDocumentHold(string name) : IDeviceDocumentHold
{
    public Task<bool> TakeAsync() => BrowserInterop.HoldTakeAsync(name);
}
