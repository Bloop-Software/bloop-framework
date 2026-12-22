using Foundation;

namespace Bloop.Client.iOS;

public static class AppleInstall
{
    // Apple gives an app no direct word on where it was installed from. A copy from
    // TestFlight, or put on a device by a developer, is told apart from one from the App
    // Store by the name of the receipt it would keep its purchases in.
    public static bool IsFromAppStore =>
#pragma warning disable CA1422 // Deprecated since iOS 18, with nothing that replaces it for this.
        NSBundle.MainBundle.AppStoreReceiptUrl?.LastPathComponent != "sandboxReceipt";
#pragma warning restore CA1422
}
