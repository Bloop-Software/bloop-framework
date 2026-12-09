using UIKit;

namespace Bloop.Client.iOS;

// Since iOS 16 the name is the model ("iPhone", "iPad") unless the app holds an
// entitlement for the name the person gave the device.
public sealed class IosDeviceInfo : IDeviceInfo
{
    public string DeviceName { get; } = UIDevice.CurrentDevice.Name;
}
