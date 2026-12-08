using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Bloop.Client.Desktop;

// macOS hands an app a universal link (an https address it has claimed through its
// associated domains) as a user activity sent to the application's delegate, not as an
// address to open. A delegate without a handler for it never sees the link, so this adds
// one to whatever delegate the application has, unless it handles user activities itself.
[SupportedOSPlatform("macos")]
public sealed partial class MacWebLinkSource : IWebLinkSource
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const string BrowsingWeb = "NSUserActivityTypeBrowsingWeb";

    private static Action<string>? s_opened;

    // Must be called once the application and its delegate exist, before the run loop
    // starts delivering events.
    public void Listen(Action<string> opened)
    {
        var application = Send(objc_getClass("NSApplication"), sel_registerName("sharedApplication"));
        var applicationDelegate = application == 0 ? 0 : Send(application, sel_registerName("delegate"));

        if (applicationDelegate != 0)
            AddHandler(object_getClass(applicationDelegate), opened);
    }

    internal static unsafe bool AddHandler(nint delegateClass, Action<string> opened)
    {
        s_opened = opened;

        delegate* unmanaged<nint, nint, nint, nint, nint, byte> handler = &ContinueUserActivity;
        var types = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "B@:@@@?" : "c@:@@@?";

        return class_addMethod(
            delegateClass, sel_registerName("application:continueUserActivity:restorationHandler:"), (nint)handler, types) != 0;
    }

    // The address of a web-browsing activity; null for any other kind.
    internal static string? WebLink(nint activity)
    {
        if (activity == 0 || Text(Send(activity, sel_registerName("activityType"))) != BrowsingWeb)
            return null;

        var url = Send(activity, sel_registerName("webpageURL"));
        return url == 0 ? null : Text(Send(url, sel_registerName("absoluteString")));
    }

    [UnmanagedCallersOnly]
    private static byte ContinueUserActivity(nint self, nint selector, nint application, nint activity, nint restorationHandler)
    {
        // Nothing may be thrown back into the operating system's code.
        try
        {
            if (WebLink(activity) is not { } link || s_opened is not { } opened)
                return 0;

            opened(link);
            return 1;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static string? Text(nint nsString) =>
        nsString == 0 ? null : Marshal.PtrToStringUTF8(Send(nsString, sel_registerName("UTF8String")));

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    internal static partial nint Send(nint receiver, nint selector);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    internal static partial nint Send(nint receiver, nint selector, nint argument);

    [LibraryImport(ObjC, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint objc_getClass(string name);

    [LibraryImport(ObjC, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint sel_registerName(string name);

    [LibraryImport(ObjC)]
    private static partial nint object_getClass(nint instance);

    [LibraryImport(ObjC, StringMarshalling = StringMarshalling.Utf8)]
    private static partial byte class_addMethod(nint targetClass, nint selector, nint implementation, string types);
}
