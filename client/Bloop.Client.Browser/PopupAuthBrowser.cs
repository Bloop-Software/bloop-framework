using System.Runtime.Versioning;
using System.Web;

namespace Bloop.Client.Browser;

// Browser sign-in: the flow runs in a window of its own and ends on the app's own
// signin-callback.html, which reports the answer on a channel only pages of the app's
// origin share. The app keeps running meanwhile, and the code is no use to anyone without
// the verifier the app holds. The server must list the callback page in
// Core:Auth:AllowedClientRedirectUrls.
[SupportedOSPlatform("browser")]
public sealed class PopupAuthBrowser(TimeSpan? timeout = null) : IAuthBrowser
{
    public const string CallbackPath = "/_content/Bloop.Client.Browser/signin-callback.html";

    // As long as the longest hosted sign-in, an emailed code's 30 minutes.
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(30);

    private readonly TimeSpan _timeout = timeout ?? DefaultTimeout;

    public static string CallbackAddress(string origin) => origin.TrimEnd('/') + CallbackPath;

    public Task<IAuthBrowserSession> BeginAsync(CancellationToken cancellationToken = default)
    {
        // This runs before the sign-in's first request to the server, while the click that
        // started it still counts, so the window is opened now and given its address later.
        if (!BrowserInterop.OpenSignInWindow())
            throw new ClientFailureException(ApiErrorCodes.SignInWindowBlocked, "The browser blocked the sign-in window");

        return Task.FromResult<IAuthBrowserSession>(new Session(CallbackAddress(BrowserInterop.Origin()), _timeout));
    }

    private sealed class Session(string redirectUri, TimeSpan timeout) : IAuthBrowserSession
    {
        private bool _finished;

        public string RedirectUri => redirectUri;

        public async Task<IReadOnlyDictionary<string, string>> OpenAndWaitAsync(
            string address, string expectedState, CancellationToken cancellationToken = default)
        {
            var uri = AuthBrowserAddress.Validate(address);
            var answer = new TaskCompletionSource<IReadOnlyDictionary<string, string>>(TaskCreationOptions.RunContinuationsAsynchronously);

            // An answer for another sign-in, perhaps from another tab, is ignored.
            BrowserInterop.ListenForSignIn(query =>
            {
                var parameters = Parse(query);
                if (parameters.TryGetValue("state", out var state) && state == expectedState)
                    answer.TrySetResult(parameters);
            });

            try
            {
                if (!BrowserInterop.NavigateSignInWindow(uri.AbsoluteUri))
                    throw new ClientFailureException(ApiErrorCodes.SignInWindowBlocked, "The browser blocked the sign-in window");

                using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutSource.CancelAfter(timeout);

                try
                {
                    var result = await answer.Task.WaitAsync(timeoutSource.Token);
                    _finished = true;
                    return result;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException("The sign-in was not finished in time");
                }
            }
            finally
            {
                BrowserInterop.StopListeningForSignIn();
            }
        }

        public ValueTask DisposeAsync()
        {
            BrowserInterop.StopListeningForSignIn();
            if (!_finished)
                BrowserInterop.CloseSignInWindow();

            return ValueTask.CompletedTask;
        }

        private static Dictionary<string, string> Parse(string query)
        {
            var values = HttpUtility.ParseQueryString(query);
            return values.AllKeys
                .Where(key => key != null)
                .ToDictionary(key => key!, key => values[key] ?? "", StringComparer.Ordinal);
        }
    }
}
