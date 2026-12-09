using System.Collections.Concurrent;
using System.Web;
using Android.Content;
using AndroidUri = Android.Net.Uri;

namespace Bloop.Client.Android;

// Android sign-in: the flow runs in the user's browser, which is sent back to the app's
// own scheme at the end. An activity the app declares for that address, derived from
// AuthCallbackActivity, hands the redirect to the session waiting for it.
public sealed class SchemeAuthBrowser(Context context, string scheme, TimeSpan? timeout = null) : IAuthBrowser
{
    // As long as the longest hosted sign-in, an emailed code's 30 minutes.
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(30);

    private static readonly ConcurrentDictionary<string, TaskCompletionSource<IReadOnlyDictionary<string, string>>> Waiting = new();

    private readonly TimeSpan _timeout = timeout ?? DefaultTimeout;

    public Task<IAuthBrowserSession> BeginAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IAuthBrowserSession>(new Session(context, $"{scheme}://auth/callback", _timeout));

    // Called by the callback activity. A redirect no session is waiting for, perhaps one
    // another app sent to the scheme, is ignored.
    public static bool Complete(Uri redirect)
    {
        var query = HttpUtility.ParseQueryString(redirect.Query);
        var parameters = query.AllKeys
            .Where(key => key != null)
            .ToDictionary(key => key!, key => query[key] ?? "", StringComparer.Ordinal);

        return parameters.TryGetValue("state", out var state)
            && Waiting.TryRemove(state, out var waiting)
            && waiting.TrySetResult(parameters);
    }

    private sealed class Session(Context context, string redirectUri, TimeSpan timeout) : IAuthBrowserSession
    {
        private string? _state;

        public string RedirectUri => redirectUri;

        public async Task<IReadOnlyDictionary<string, string>> OpenAndWaitAsync(
            string address, string expectedState, CancellationToken cancellationToken = default)
        {
            var uri = AuthBrowserAddress.Validate(address);
            var waiting = new TaskCompletionSource<IReadOnlyDictionary<string, string>>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!Waiting.TryAdd(expectedState, waiting))
                throw new InvalidOperationException("A sign-in with this state is already waiting");
            _state = expectedState;

            var intent = new Intent(Intent.ActionView, AndroidUri.Parse(uri.AbsoluteUri));
            intent.AddFlags(ActivityFlags.NewTask);
            context.StartActivity(intent);

            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout);

            try
            {
                return await waiting.Task.WaitAsync(timeoutSource.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("The sign-in was not finished in time");
            }
        }

        public ValueTask DisposeAsync()
        {
            if (_state != null)
                Waiting.TryRemove(_state, out _);

            return ValueTask.CompletedTask;
        }
    }
}
