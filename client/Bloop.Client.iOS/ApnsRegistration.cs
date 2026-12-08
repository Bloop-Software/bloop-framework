using Foundation;
using UIKit;
using UserNotifications;

namespace Bloop.Client.iOS;

// Gets the device token from Apple's push service once the person allows notifications.
// iOS gives the token to the app delegate, so the app's delegate passes it to Registered
// and Failed.
public sealed class ApnsRegistration
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly Lock _lock = new();
    private TaskCompletionSource<string?>? _waiting;

    public string? Token { get; private set; }

    // Raised on the main thread when Apple gives the device a different token.
    public event EventHandler? TokenChanged;

    // Null when the person turns notifications down or the device cannot be registered,
    // as in a simulator or a build without the push entitlement.
    public async Task<string?> RequestAsync(CancellationToken cancellationToken = default)
    {
        var (granted, _) = await UNUserNotificationCenter.Current.RequestAuthorizationAsync(
            UNAuthorizationOptions.Alert | UNAuthorizationOptions.Badge | UNAuthorizationOptions.Sound);
        if (!granted)
            return null;

        TaskCompletionSource<string?> waiting;
        lock (_lock)
            waiting = _waiting ??= new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        UIApplication.SharedApplication.BeginInvokeOnMainThread(UIApplication.SharedApplication.RegisterForRemoteNotifications);

        try
        {
            return await waiting.Task.WaitAsync(Patience, cancellationToken);
        }
        catch (TimeoutException)
        {
            return Token;
        }
    }

    public void Registered(NSData deviceToken)
    {
        var token = Convert.ToHexStringLower(deviceToken.ToArray());
        var changed = token != Token;
        Token = token;

        Complete(token);
        if (changed)
            TokenChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Failed(NSError error) => Complete(null);

    private void Complete(string? token)
    {
        TaskCompletionSource<string?>? waiting;
        lock (_lock)
        {
            waiting = _waiting;
            _waiting = null;
        }

        waiting?.TrySetResult(token);
    }
}
