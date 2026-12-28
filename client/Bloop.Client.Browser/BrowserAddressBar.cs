using System.Runtime.Versioning;

namespace Bloop.Client.Browser;

[SupportedOSPlatform("browser")]
public sealed class BrowserAddressBar : IAddressBar
{
    public string Path => BrowserInterop.AddressPath();

    public void Show(string path, bool replace) => BrowserInterop.AddressShow(path, replace);

    public void Listen(Action<string> moved) => BrowserInterop.AddressListen(moved);
}
