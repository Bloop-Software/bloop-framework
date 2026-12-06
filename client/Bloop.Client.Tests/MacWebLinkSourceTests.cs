using Bloop.Client.Desktop;
using System.Runtime.InteropServices;
using Xunit;

namespace Bloop.Client.Tests;

// Drives the handler the way AppKit would, on a delegate class made for the test, with
// user activities made by Foundation itself.
public class MacWebLinkSourceTests
{
    private const string Link = "https://my.synchrone.app/invite/abcdefgh1234";

    private static readonly nint ContinueSelector = OperatingSystem.IsMacOS()
        ? MacWebLinkSource.sel_registerName("application:continueUserActivity:restorationHandler:")
        : 0;

    public MacWebLinkSourceTests()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "User activities exist only on macOS");
        NativeLibrary.Load("/System/Library/Frameworks/Foundation.framework/Foundation");
    }

    private static nint Send(nint receiver, string selector, nint argument = 0) =>
        argument == 0
            ? MacWebLinkSource.Send(receiver, MacWebLinkSource.sel_registerName(selector))
            : MacWebLinkSource.Send(receiver, MacWebLinkSource.sel_registerName(selector), argument);

    private static nint NSString(string text)
    {
        var utf8 = Marshal.StringToCoTaskMemUTF8(text);
        try
        {
            return Send(MacWebLinkSource.objc_getClass("NSString"), "stringWithUTF8String:", utf8);
        }
        finally
        {
            Marshal.FreeCoTaskMem(utf8);
        }
    }

    private static nint Activity(string type, string? url)
    {
        var activity = Send(Send(MacWebLinkSource.objc_getClass("NSUserActivity"), "alloc"), "initWithActivityType:", NSString(type));
        if (url != null)
            Send(activity, "setWebpageURL:", Send(MacWebLinkSource.objc_getClass("NSURL"), "URLWithString:", NSString(url)));
        return activity;
    }

    private static nint NewDelegate(out nint delegateClass)
    {
        delegateClass = objc_allocateClassPair(MacWebLinkSource.objc_getClass("NSObject"), $"BloopTestDelegate{Guid.NewGuid():N}", 0);
        objc_registerClassPair(delegateClass);
        return Send(Send(delegateClass, "alloc"), "init");
    }

    [Fact]
    public void AWebBrowsingActivity_GivesItsAddress()
    {
        Assert.Equal(Link, MacWebLinkSource.WebLink(Activity("NSUserActivityTypeBrowsingWeb", Link)));
    }

    [Fact]
    public void OtherActivities_AreNotLinks()
    {
        Assert.Null(MacWebLinkSource.WebLink(Activity("app.synchrone.editing", Link)));
        Assert.Null(MacWebLinkSource.WebLink(Activity("NSUserActivityTypeBrowsingWeb", null)));
        Assert.Null(MacWebLinkSource.WebLink(0));
    }

    [Fact]
    public void TheDelegate_IsGivenAHandler_ThatPassesLinksOn_AndTurnsDownTheRest()
    {
        var instance = NewDelegate(out var delegateClass);
        var opened = new List<string>();

        Assert.True(MacWebLinkSource.AddHandler(delegateClass, opened.Add));
        Assert.Equal(1, ContinueUserActivity(instance, ContinueSelector, 0, Activity("NSUserActivityTypeBrowsingWeb", Link), 0));
        Assert.Equal(0, ContinueUserActivity(instance, ContinueSelector, 0, Activity("app.synchrone.editing", null), 0));

        Assert.Equal([Link], opened);
    }

    [Fact]
    public void ADelegateThatAlreadyHandlesActivities_IsLeftAlone()
    {
        NewDelegate(out var delegateClass);

        Assert.True(MacWebLinkSource.AddHandler(delegateClass, _ => { }));
        Assert.False(MacWebLinkSource.AddHandler(delegateClass, _ => { }));
    }

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern byte ContinueUserActivity(nint receiver, nint selector, nint application, nint activity, nint handler);

    [DllImport("/usr/lib/libobjc.A.dylib")]
    private static extern nint objc_allocateClassPair(nint superclass, string name, nint extraBytes);

    [DllImport("/usr/lib/libobjc.A.dylib")]
    private static extern void objc_registerClassPair(nint newClass);
}
