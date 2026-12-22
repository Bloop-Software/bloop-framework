using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;

namespace Bloop.Client.Browser;

[SupportedOSPlatform("browser")]
public static class BrowserClient
{
    // Loads the script the browser services call into. Await it before the app starts.
    public static Task InitialiseAsync() => JSHost.ImportAsync(BrowserInterop.Module, BrowserInterop.ModulePath);

    // Keeps what the app no longer shows from filling the page's memory, for as long as the
    // page is open.
    public static void CollectInQuietTimes() =>
        _ = new QuietTimeCollector(TimeProvider.System, static () => GC.CollectionCount(0), GC.Collect).RunAsync(CancellationToken.None);

    // The address the page was opened at.
    public static string Origin => BrowserInterop.Origin();

    // Calls back each time the page comes back into view, for as long as it is open.
    public static void WhenShown(Action shown) => BrowserInterop.WhenShown(shown);
}
