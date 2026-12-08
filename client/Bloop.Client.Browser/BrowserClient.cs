using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;

namespace Bloop.Client.Browser;

[SupportedOSPlatform("browser")]
public static class BrowserClient
{
    // Loads the script the browser services call into. Await it before the app starts.
    public static Task InitialiseAsync() => JSHost.ImportAsync(BrowserInterop.Module, BrowserInterop.ModulePath);

    // The address the page was opened at.
    public static string Origin => BrowserInterop.Origin();
}
