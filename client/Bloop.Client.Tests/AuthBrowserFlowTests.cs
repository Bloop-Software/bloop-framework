using Bloop.Client.Desktop;
using System.Net;
using Xunit;

namespace Bloop.Client.Tests;

public class AuthBrowserFlowTests
{
    private const string Authorize = "https://login.example/authorize?x=1";

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    // A browser that comes back with whatever the test says, as anything on the device
    // could make it.
    private sealed class StubBrowser(Func<string, Dictionary<string, string>> answer) : IAuthBrowser
    {
        public const string Redirect = "https://app.example/signin-callback.html";

        public Func<string, Dictionary<string, string>> Answer => answer;

        public int Begun { get; private set; }
        public int Closed { get; private set; }
        public string? Opened { get; private set; }
        public string? ExpectedState { get; private set; }

        public Task<IAuthBrowserSession> BeginAsync(CancellationToken cancellationToken = default)
        {
            Begun++;
            return Task.FromResult<IAuthBrowserSession>(new Session(this));
        }

        private sealed class Session(StubBrowser owner) : IAuthBrowserSession
        {
            public string RedirectUri => Redirect;

            public Task<IReadOnlyDictionary<string, string>> OpenAndWaitAsync(
                string address, string expectedState, CancellationToken cancellationToken = default)
            {
                owner.Opened = address;
                owner.ExpectedState = expectedState;
                return Task.FromResult<IReadOnlyDictionary<string, string>>(owner.Answer(expectedState));
            }

            public ValueTask DisposeAsync()
            {
                owner.Closed++;
                return ValueTask.CompletedTask;
            }
        }
    }

    [Fact]
    public async Task RunAsync_GivesTheServerTheBrowsersAddressAndAStateOfItsKind_AndHandsBackTheAnswer()
    {
        var browser = new StubBrowser(state => new() { ["code"] = "abc", ["state"] = state });
        (string RedirectUri, string State)? asked = null;

        var answer = await AuthBrowserFlow.RunAsync(
            browser,
            "signin",
            (redirectUri, state, _) =>
            {
                asked = (redirectUri, state);
                return Task.FromResult(Authorize);
            },
            Cancellation);

        Assert.Equal(StubBrowser.Redirect, asked!.Value.RedirectUri);
        Assert.Matches("^signin\\.[A-Za-z0-9_-]{22}$", asked.Value.State);
        Assert.Equal(asked.Value.State, browser.ExpectedState);
        Assert.Equal(Authorize, browser.Opened);
        Assert.Equal("abc", answer["code"]);
        Assert.Equal(1, browser.Closed);
    }

    // A browser app may open its window only while the press that started the flow counts.
    [Fact]
    public async Task RunAsync_AsksForTheBrowserBeforeItWaitsForAnything()
    {
        var browser = new StubBrowser(state => new() { ["state"] = state });
        var server = new TaskCompletionSource<string>();

        var running = AuthBrowserFlow.RunAsync(browser, "signin", (_, _, _) => server.Task, Cancellation);

        Assert.Equal(1, browser.Begun);
        Assert.Null(browser.Opened);

        server.SetResult(Authorize);
        await running;

        Assert.Equal(Authorize, browser.Opened);
    }

    [Fact]
    public void NewState_IsDifferentEveryTime_AndRefusesAPurposeThatCouldPassForAnother()
    {
        Assert.NotEqual(AuthBrowserFlow.NewState("calendar"), AuthBrowserFlow.NewState("calendar"));
        Assert.Throws<ArgumentException>(() => AuthBrowserFlow.NewState(""));
        Assert.Throws<ArgumentException>(() => AuthBrowserFlow.NewState("sign.in"));
        Assert.Throws<ArgumentException>(() => AuthBrowserFlow.NewState("sign in"));
    }

    public static TheoryData<Func<string, string?>> StatesOfOtherFlows() => new()
    {
        _ => null,
        _ => "",
        _ => "someone-elses",
        _ => AuthBrowserFlow.NewState("signin"),
        _ => AuthBrowserFlow.NewState("calendar"),
        // The same flow's own random part, under another kind's name.
        state => "calendar" + state[state.IndexOf('.')..],
        state => state[(state.IndexOf('.') + 1)..],
        state => state.ToUpperInvariant(),
    };

    [Theory]
    [MemberData(nameof(StatesOfOtherFlows))]
    public async Task RunAsync_AnswerWithoutThisFlowsState_IsNotHandedBack(Func<string, string?> returned)
    {
        var browser = new StubBrowser(state =>
        {
            var answer = new Dictionary<string, string> { ["status"] = "connected", ["code"] = "abc" };
            if (returned(state) is { } other)
                answer["state"] = other;
            return answer;
        });

        await Assert.ThrowsAsync<AuthBrowserAnswerException>(
            () => AuthBrowserFlow.RunAsync(browser, "signin", (_, _, _) => Task.FromResult(Authorize), Cancellation));
        Assert.Equal(1, browser.Closed);
    }

    [Fact]
    public async Task RunAsync_ServerWillNotStart_ClosesTheBrowserItOpened()
    {
        var browser = new StubBrowser(state => new() { ["state"] = state });

        await Assert.ThrowsAsync<HttpRequestException>(() => AuthBrowserFlow.RunAsync(
            browser, "signin", (_, _, _) => throw new HttpRequestException("offline"), Cancellation));

        Assert.Equal(1, browser.Closed);
        Assert.Null(browser.Opened);
    }

    // Where the flow waits on a real address, an answer to another kind of flow that
    // reaches it does not end the wait.
    [Fact]
    public async Task RunAsync_OverTheLoopbackBrowser_WaitsThroughAnswersToOtherKindsOfFlow()
    {
        var redirect = new TaskCompletionSource<(string Uri, string State)>();
        var running = AuthBrowserFlow.RunAsync(
            new LoopbackAuthBrowser(_ => { }),
            "calendar",
            (redirectUri, state, _) =>
            {
                redirect.SetResult((redirectUri, state));
                return Task.FromResult(Authorize);
            },
            Cancellation);
        var (uri, state) = await redirect.Task;
        using var http = new HttpClient();

        var signIn = await http.GetAsync($"{uri}?code=abc&state={AuthBrowserFlow.NewState("signin")}", Cancellation);
        var sameRandomPart = await http.GetAsync($"{uri}?code=abc&state=signin{state[state.IndexOf('.')..]}", Cancellation);

        Assert.Equal(HttpStatusCode.BadRequest, signIn.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, sameRandomPart.StatusCode);
        Assert.False(running.IsCompleted);

        await http.GetAsync($"{uri}?status=connected&state={state}", Cancellation);

        Assert.Equal("connected", (await running)["status"]);
    }
}
