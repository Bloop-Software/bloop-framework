using System.Runtime.Versioning;

namespace Bloop.Client.Browser;

[SupportedOSPlatform("browser")]
public sealed class BrowserDeviceInfo : IDeviceInfo
{
    public string DeviceName { get; } = BrowserInterop.DeviceName();
}
