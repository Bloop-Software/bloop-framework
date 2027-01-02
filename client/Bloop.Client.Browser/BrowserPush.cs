using System.Runtime.Versioning;
using System.Text.Json;

namespace Bloop.Client.Browser;

public enum BrowserPushPermission
{
    // The browser has no Web Push, or keeps it from this page.
    Unsupported,
    NotAsked,
    Allowed,
    Refused,
}

// Where a push service takes messages for this browser, and the keys they are encrypted
// to, as the browser gives them (base64url).
public sealed record BrowserPushSubscription(string Endpoint, string P256dh, string Auth);

// Web Push for the page: what the server sends is shown by push-worker.js, whether or not
// the page is open. ServerKey is the public key of the pair the server signs what it
// pushes with (VAPID), in base64url.
[SupportedOSPlatform("browser")]
public sealed class BrowserPush(string serverKey)
{
    public BrowserPushPermission Permission => BrowserInterop.PushPermission() switch
    {
        "default" => BrowserPushPermission.NotAsked,
        "granted" => BrowserPushPermission.Allowed,
        "denied" => BrowserPushPermission.Refused,
        _ => BrowserPushPermission.Unsupported,
    };

    // The subscription the browser already has, which asks the person nothing. Null
    // until SubscribeAsync has made one, and after UnsubscribeAsync.
    public async Task<BrowserPushSubscription?> CurrentAsync() => Read(await BrowserInterop.PushCurrentAsync(serverKey));

    // Asks the person to allow notifications if they have not been asked, which a browser
    // only lets a page do while it handles a click. Null when they refuse.
    public async Task<BrowserPushSubscription?> SubscribeAsync() => Read(await BrowserInterop.PushSubscribeAsync(serverKey));

    public Task UnsubscribeAsync() => BrowserInterop.PushUnsubscribeAsync();

    // Calls back with the address a notification names when it is clicked while the page
    // is open. Clicked without a page open, the browser opens that address instead.
    public static void WhenOpened(Action<string> opened) => BrowserInterop.PushListen(opened);

    // Calls back when the push service has replaced the subscription while the page is
    // open. CurrentAsync then gives the new one, which the server has yet to be told of.
    public static void WhenReplaced(Action replaced) => BrowserInterop.PushWatch(replaced);

    private static BrowserPushSubscription? Read(string? json)
    {
        if (json == null)
            return null;

        using var document = JsonDocument.Parse(json);
        var subscription = document.RootElement;
        return new BrowserPushSubscription(
            subscription.GetProperty("endpoint").GetString()!,
            subscription.GetProperty("p256dh").GetString()!,
            subscription.GetProperty("auth").GetString()!);
    }
}
