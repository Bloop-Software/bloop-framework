using System.Web;
using AuthenticationServices;
using Foundation;
using UIKit;

namespace Bloop.Client.iOS;

// iOS sign-in: the flow runs in the system's sign-in sheet, which shares Safari's
// cookies and passkeys, and hands back the redirect to the app's scheme itself. No other
// app can receive that redirect, so the scheme needs no claim in Info.plist.
public sealed class WebAuthenticationSessionAuthBrowser(string scheme, Func<UIWindow?>? anchor = null) : IAuthBrowser
{
    private readonly Func<UIWindow?> _anchor = anchor ?? KeyWindow.Find;

    public Task<IAuthBrowserSession> BeginAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IAuthBrowserSession>(new Session(scheme, _anchor));

    private sealed class Session(string scheme, Func<UIWindow?> anchor) : IAuthBrowserSession
    {
        private ASWebAuthenticationSession? _session;

        public string RedirectUri => $"{scheme}://auth/callback";

        public async Task<IReadOnlyDictionary<string, string>> OpenAndWaitAsync(
            string address, string expectedState, CancellationToken cancellationToken = default)
        {
            var uri = AuthBrowserAddress.Validate(address);
            var completion = new TaskCompletionSource<NSUrl>(TaskCreationOptions.RunContinuationsAsynchronously);

            await OnMainThread(() =>
            {
                void Finished(NSUrl? callback, NSError? error)
                {
                    if (callback != null)
                        completion.TrySetResult(callback);
                    else if (error?.Code == (long)ASWebAuthenticationSessionErrorCode.CanceledLogin)
                        completion.TrySetCanceled();
                    else
                        completion.TrySetException(new InvalidOperationException(error?.LocalizedDescription ?? "The sign-in sheet closed without an answer"));
                }

                var url = new NSUrl(uri.AbsoluteUri);
                _session = OperatingSystem.IsIOSVersionAtLeast(17, 4)
                    ? new ASWebAuthenticationSession(url, ASWebAuthenticationSessionCallback.Create(scheme), Finished)
                    : new ASWebAuthenticationSession(url, scheme, Finished);
                _session.PresentationContextProvider = new Anchor(anchor);
                _session.PrefersEphemeralWebBrowserSession = false;

                if (!_session.Start())
                    throw new InvalidOperationException("The sign-in sheet could not be opened");
            });

            using var registration = cancellationToken.Register(() => UIApplication.SharedApplication.BeginInvokeOnMainThread(() => _session?.Cancel()));
            var redirect = await completion.Task;

            var query = HttpUtility.ParseQueryString(redirect.Query ?? "");
            var parameters = query.AllKeys
                .Where(key => key != null)
                .ToDictionary(key => key!, key => query[key] ?? "", StringComparer.Ordinal);

            if (!parameters.TryGetValue("state", out var state) || state != expectedState)
                throw new InvalidOperationException("The sign-in answer belongs to another sign-in");

            return parameters;
        }

        public ValueTask DisposeAsync()
        {
            if (_session is { } session)
                UIApplication.SharedApplication.BeginInvokeOnMainThread(session.Cancel);

            return ValueTask.CompletedTask;
        }

        private static Task OnMainThread(Action action)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            UIApplication.SharedApplication.BeginInvokeOnMainThread(() =>
            {
                try
                {
                    action();
                    done.SetResult();
                }
                catch (Exception exception)
                {
                    done.SetException(exception);
                }
            });

            return done.Task;
        }
    }

    private sealed class Anchor(Func<UIWindow?> window) : NSObject, IASWebAuthenticationPresentationContextProviding
    {
        public UIWindow GetPresentationAnchor(ASWebAuthenticationSession session) =>
            window() ?? throw new InvalidOperationException("There is no window to show the sign-in sheet over");
    }
}
