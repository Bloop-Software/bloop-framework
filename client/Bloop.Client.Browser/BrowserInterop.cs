using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;

namespace Bloop.Client.Browser;

[SupportedOSPlatform("browser")]
internal static partial class BrowserInterop
{
    public const string Module = "bloop-client";

    public const string ModulePath = "/_content/Bloop.Client.Browser/bloop-client.js";

    [JSImport("secretGet", Module)]
    public static partial Task<string?> SecretGetAsync(string name);

    [JSImport("secretSet", Module)]
    public static partial Task SecretSetAsync(string name, string value);

    [JSImport("secretRemove", Module)]
    public static partial Task SecretRemoveAsync(string name);

    [JSImport("holdTake", Module)]
    public static partial Task<bool> HoldTakeAsync(string name);

    [JSImport("offlineGet", Module)]
    public static partial Task<string?> OfflineGetAsync(string name);

    [JSImport("offlineSet", Module)]
    public static partial Task OfflineSetAsync(string name, string value);

    [JSImport("offlineClear", Module)]
    public static partial Task OfflineClearAsync();

    [JSImport("preferenceGet", Module)]
    public static partial string? PreferenceGet(string name);

    [JSImport("preferenceSet", Module)]
    public static partial void PreferenceSet(string name, string value);

    [JSImport("preferenceRemove", Module)]
    public static partial void PreferenceRemove(string name);

    [JSImport("origin", Module)]
    public static partial string Origin();

    [JSImport("deviceName", Module)]
    public static partial string DeviceName();

    [JSImport("openSignInWindow", Module)]
    public static partial bool OpenSignInWindow();

    [JSImport("navigateSignInWindow", Module)]
    public static partial bool NavigateSignInWindow(string address);

    [JSImport("closeSignInWindow", Module)]
    public static partial void CloseSignInWindow();

    [JSImport("listenForSignIn", Module)]
    public static partial void ListenForSignIn([JSMarshalAs<JSType.Function<JSType.String>>] Action<string> received);

    [JSImport("stopListeningForSignIn", Module)]
    public static partial void StopListeningForSignIn();

    [JSImport("latestBuild", Module)]
    public static partial Task<string> LatestBuildAsync();

    [JSImport("reload", Module)]
    public static partial void Reload();

    [JSImport("whenShown", Module)]
    public static partial void WhenShown([JSMarshalAs<JSType.Function>] Action shown);

    [JSImport("addressPath", Module)]
    public static partial string AddressPath();

    [JSImport("addressShow", Module)]
    public static partial void AddressShow(string path, bool replace);

    [JSImport("addressListen", Module)]
    public static partial void AddressListen([JSMarshalAs<JSType.Function<JSType.String>>] Action<string> moved);

    [JSImport("pushPermission", Module)]
    public static partial string PushPermission();

    [JSImport("pushCurrent", Module)]
    public static partial Task<string?> PushCurrentAsync(string key);

    [JSImport("pushSubscribe", Module)]
    public static partial Task<string?> PushSubscribeAsync(string key);

    [JSImport("pushUnsubscribe", Module)]
    public static partial Task PushUnsubscribeAsync();

    [JSImport("pushListen", Module)]
    public static partial void PushListen([JSMarshalAs<JSType.Function<JSType.String>>] Action<string> opened);

    [JSImport("pushWatch", Module)]
    public static partial void PushWatch([JSMarshalAs<JSType.Function>] Action replaced);
}
