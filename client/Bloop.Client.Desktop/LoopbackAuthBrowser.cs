using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Bloop.Client.Desktop;

// Desktop sign-in: listens on a loopback port, opens the system browser, and completes
// when the browser is redirected back to that port.
public sealed class LoopbackAuthBrowser(Action<Uri>? openBrowser = null, TimeSpan? timeout = null) : IAuthBrowser
{
    private readonly Action<Uri> _openBrowser = openBrowser ?? OpenInDefaultBrowser;
    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromMinutes(5);

    public Task<IAuthBrowserSession> BeginAsync(CancellationToken cancellationToken = default)
    {
        // Another process could claim a port between choosing it and listening on it,
        // so retry with a fresh one.
        for (var attempt = 0; ; attempt++)
        {
            var port = FindFreePort();
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/callback/");

            try
            {
                listener.Start();
                return Task.FromResult<IAuthBrowserSession>(
                    new Session(listener, $"http://127.0.0.1:{port}/callback", _openBrowser, _timeout));
            }
            catch (HttpListenerException) when (attempt < 5)
            {
                listener.Close();
            }
        }
    }

    private static int FindFreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        try
        {
            return ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        finally
        {
            probe.Stop();
        }
    }

    private static void OpenInDefaultBrowser(Uri address) =>
        Process.Start(new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true });

    private sealed class Session(
        HttpListener listener, string redirectUri, Action<Uri> openBrowser, TimeSpan timeout) : IAuthBrowserSession
    {
        private const string PageStyle =
            "<style>body{font-family:system-ui,sans-serif;margin:15vh auto;max-width:28rem;text-align:center;color:#222}" +
            "@media(prefers-color-scheme:dark){body{background:#1c1c1e;color:#eee}}</style>";

        public string RedirectUri => redirectUri;

        public async Task<IReadOnlyDictionary<string, string>> OpenAndWaitAsync(
            string address, string expectedState, CancellationToken cancellationToken = default)
        {
            openBrowser(AuthBrowserAddress.Validate(address));

            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout);

            while (true)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync().WaitAsync(timeoutSource.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException("Sign-in was not completed in the browser in time");
                }

                var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var key in context.Request.QueryString.AllKeys)
                {
                    if (key != null)
                        parameters[key] = context.Request.QueryString[key] ?? "";
                }

                // Any local program or web page can reach this port. Only the redirect
                // that carries this flow's state is the real answer.
                var isAnswer = context.Request.HttpMethod == "GET"
                    && parameters.TryGetValue("state", out var state)
                    && state == expectedState;

                await RespondAsync(context, isAnswer);

                if (isAnswer)
                    return parameters;
            }
        }

        // The browser may already have gone; that must not lose the answer just received.
        private static async Task RespondAsync(HttpListenerContext context, bool isAnswer)
        {
            try
            {
                if (!isAnswer)
                {
                    context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                    context.Response.Close();
                    return;
                }

                var body = Encoding.UTF8.GetBytes(AnswerPage());
                context.Response.ContentType = "text/html; charset=utf-8";
                context.Response.ContentLength64 = body.Length;
                await context.Response.OutputStream.WriteAsync(body);
                context.Response.Close();
            }
            catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException)
            {
            }
        }

        private static string AnswerPage() =>
            "<!doctype html><html><head><meta charset=\"utf-8\"><title>" + WebUtility.HtmlEncode(ClientStrings.BrowserPageTitle) +
            "</title>" + PageStyle + "</head><body><h2>" + WebUtility.HtmlEncode(ClientStrings.BrowserReturnToApp) +
            "</h2><p>" + WebUtility.HtmlEncode(ClientStrings.BrowserCloseWindow) + "</p></body></html>";

        public ValueTask DisposeAsync()
        {
            listener.Close();
            return ValueTask.CompletedTask;
        }
    }
}

public sealed class DesktopDeviceInfo : IDeviceInfo
{
    public string DeviceName => Environment.MachineName;
}
