using System.Runtime.Versioning;
using System.Web;

namespace Bloop.Client.Browser;

// Browser sign-in: the flow runs in a window of its own and ends on the app's own
// signin-callback.html, which reports the answer on a channel only pages of the app's
// origin share. The app keeps running meanwhile, and the code is no use to anyone without
// the verifier the app holds. The server must list the callback page in
// Core:Auth:AllowedClientRedirectUrls. Every flow the app sends through the browser,
// consent to something as much as sign-in, comes back to that one page; the state each
// waits for, which names its kind, is what tells their answers apart.
[SupportedOSPlatform("browser")]
public sealed class PopupAuthBrowser(TimeSpan? timeout = null) : IAuthBrowser
{
    public const string CallbackPath = "/_content/Bloop.Client.Browser/signin-callback.html";

    // As long as the longest hosted sign-in, an emailed code's 30 minutes.
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(30);

    private readonly TimeSpan _timeout = timeout ?? DefaultTimeout;

    public static string CallbackAddress(string origin) => origin.TrimEnd('/') + CallbackPath;

    // The page has one sign-in window and one channel, whichever flow is using them.
    private static Session? _open;

    public Task<IAuthBrowserSession> BeginAsync(CancellationToken cancellationToken = default)
    {
        // This runs before the sign-in's first request to the server, while the click that
        // started it still counts, so the window is opened now and given its address later.
        if (!BrowserInterop.OpenSignInWindow())
            throw new ClientFailureException(ApiErrorCodes.SignInWindowBlocked, "The browser blocked the sign-in window");

        // A flow begun while another waits has just taken the window from it. The earlier
        // one ends as though the person had closed it, and leaves the window and the
        // channel to the flow that now has them.
        _open?.GiveWay();
        return Task.FromResult<IAuthBrowserSession>(_open = new Session(CallbackAddress(BrowserInterop.Origin()), _timeout));
    }

    private sealed class Session(string redirectUri, TimeSpan timeout) : IAuthBrowserSession
    {
        private readonly TaskCompletionSource<IReadOnlyDictionary<string, string>> _answer =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private bool _finished;
        private bool _gaveWay;

        public string RedirectUri => redirectUri;

        public void GiveWay()
        {
            _gaveWay = true;
            _answer.TrySetCanceled();
        }

        public async Task<IReadOnlyDictionary<string, string>> OpenAndWaitAsync(
            string address, string expectedState, CancellationToken cancellationToken = default)
        {
            var uri = AuthBrowserAddress.Validate(address);
            if (_gaveWay)
                throw new OperationCanceledException("Another flow took the sign-in window");

            // An answer for another flow, perhaps from another tab, is ignored.
            BrowserInterop.ListenForSignIn(query =>
            {
                var parameters = Parse(query);
                if (parameters.TryGetValue("state", out var state) && state == expectedState)
                    _answer.TrySetResult(parameters);
            });

            try
            {
                if (!BrowserInterop.NavigateSignInWindow(uri.AbsoluteUri))
                    throw new ClientFailureException(ApiErrorCodes.SignInWindowBlocked, "The browser blocked the sign-in window");

                using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutSource.CancelAfter(timeout);

                try
                {
                    var result = await _answer.Task.WaitAsync(timeoutSource.Token);
                    _finished = true;
                    return result;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_gaveWay)
                {
                    throw new TimeoutException("The sign-in was not finished in time");
                }
            }
            finally
            {
                if (!_gaveWay)
                    BrowserInterop.StopListeningForSignIn();
            }
        }

        public ValueTask DisposeAsync()
        {
            if (_gaveWay)
                return ValueTask.CompletedTask;

            BrowserInterop.StopListeningForSignIn();
            if (!_finished)
                BrowserInterop.CloseSignInWindow();

            if (_open == this)
                _open = null;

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
