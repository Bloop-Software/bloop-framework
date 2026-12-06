using Bloop.Client.Desktop;
using System.Net;
using System.Text;
using System.Text.Json.Serialization;
using Xunit;

namespace Bloop.Client.Tests;

public sealed record Widget(string Name, int Size);

[JsonSourceGenerationOptions(System.Text.Json.JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(Widget))]
internal sealed partial class TestJsonContext : JsonSerializerContext;

internal sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    public List<(HttpMethod Method, Uri Uri, string? Body)> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add((request.Method, request.RequestUri!,
            request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));
        return respond(request);
    }
}

public class ApiClientBaseTests
{
    private sealed class WidgetApi(HttpClient http, ApiEndpoint endpoint) : ApiClientBase(http, endpoint)
    {
        public Task<Widget> GetWidgetAsync() => GetAsync("/widgets/1", TestJsonContext.Default.Widget);

        public Task<Widget> CreateAsync(Widget widget) =>
            SendAsync(HttpMethod.Post, "widgets", widget, TestJsonContext.Default.Widget, TestJsonContext.Default.Widget);

        public Task DeleteAsync() => SendAsync(HttpMethod.Delete, "/widgets/1");
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task Get_ResolvesAgainstBaseAddressIncludingItsPath_AndReadsCamelCaseJson()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, """{"name":"Gear","size":3}"""));
        var api = new WidgetApi(new HttpClient(handler), new ApiEndpoint { BaseAddress = new Uri("https://host.example/api/v1") });

        var widget = await api.GetWidgetAsync();

        Assert.Equal(new Widget("Gear", 3), widget);
        Assert.Equal("https://host.example/api/v1/widgets/1", handler.Requests.Single().Uri.AbsoluteUri);
    }

    [Fact]
    public async Task Post_SendsCamelCaseJsonBody()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.Created, """{"name":"Cog","size":5}"""));
        var api = new WidgetApi(new HttpClient(handler), new ApiEndpoint { BaseAddress = new Uri("https://host.example/") });

        await api.CreateAsync(new Widget("Cog", 5));

        Assert.Equal("""{"name":"Cog","size":5}""", handler.Requests.Single().Body);
        Assert.Equal(HttpMethod.Post, handler.Requests.Single().Method);
    }

    [Fact]
    public async Task ErrorResponse_ThrowsApiExceptionWithServerDetail()
    {
        var handler = new RecordingHandler(_ =>
            Json(HttpStatusCode.Conflict, """{"detail":"Already exists","code":"widget_exists"}"""));
        var api = new WidgetApi(new HttpClient(handler), new ApiEndpoint { BaseAddress = new Uri("https://host.example/") });

        var ex = await Assert.ThrowsAsync<ApiException>(() => api.CreateAsync(new Widget("Cog", 5)));

        Assert.Equal(HttpStatusCode.Conflict, ex.StatusCode);
        Assert.Equal("Already exists", ex.Message);
        Assert.Equal("widget_exists", ex.Code);
    }

    [Fact]
    public async Task ErrorResponseWithoutJson_StillThrowsApiException()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent("<html>bad gateway</html>"),
        });
        var api = new WidgetApi(new HttpClient(handler), new ApiEndpoint { BaseAddress = new Uri("https://host.example/") });

        var ex = await Assert.ThrowsAsync<ApiException>(() => api.DeleteAsync());

        Assert.Equal(HttpStatusCode.BadGateway, ex.StatusCode);
        Assert.Contains("502", ex.Message);
        Assert.Equal(ApiErrorCodes.ServerError, ex.Code);
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict, """{"detail":"Already exists"}""", "Already exists", null)]
    [InlineData(HttpStatusCode.Conflict, """{"code":"widget_exists"}""", "409", "widget_exists")]
    [InlineData(HttpStatusCode.TooManyRequests, "[]", "429", ApiErrorCodes.TooManyRequests)]
    [InlineData(HttpStatusCode.NotFound, "{}", "404", ApiErrorCodes.NotFound)]
    public async Task ErrorResponse_IncompleteError_KeepsWhatTheServerSaid_AndFillsInTheRest(
        HttpStatusCode status, string body, string expectedDetail, string? expectedCode)
    {
        var handler = new RecordingHandler(_ => Json(status, body));
        var api = new WidgetApi(new HttpClient(handler), new ApiEndpoint { BaseAddress = new Uri("https://host.example/") });

        var ex = await Assert.ThrowsAsync<ApiException>(() => api.DeleteAsync());

        Assert.Contains(expectedDetail, ex.Message);
        Assert.Equal(expectedCode, ex.Code);
    }

    [Fact]
    public async Task Timeout_IsReportedAsUnreachable_NotAsCancellation()
    {
        var handler = new RecordingHandler(_ => throw new TaskCanceledException("timed out"));
        var api = new WidgetApi(new HttpClient(handler), new ApiEndpoint { BaseAddress = new Uri("https://host.example/") });

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => api.GetWidgetAsync());

        Assert.Contains("did not respond in time", ex.Message);
    }

    [Fact]
    public async Task CallerCancellation_StillThrowsCancellation()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var handler = new RecordingHandler(_ => throw new TaskCanceledException());
        var api = new CancellableApi(new HttpClient(handler), new ApiEndpoint { BaseAddress = new Uri("https://host.example/") });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => api.GetAsync(cancelled.Token));
    }

    [Theory]
    [InlineData("<html>Sign in to the hotel wifi</html>")]
    [InlineData("")]
    public async Task SuccessWithUnreadableBody_ThrowsApiException(string body)
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        var api = new WidgetApi(new HttpClient(handler), new ApiEndpoint { BaseAddress = new Uri("https://host.example/") });

        var ex = await Assert.ThrowsAsync<ApiException>(() => api.GetWidgetAsync());

        Assert.Contains("could not be read", ex.Message);
        Assert.Equal(ApiErrorCodes.InvalidResponse, ex.Code);
    }

    // An unknown name and a known one the runtime has switched off fail differently.
    [Theory]
    [InlineData(HttpStatusCode.OK, "x-no-such-charset", "could not be read")]
    [InlineData(HttpStatusCode.BadGateway, "x-no-such-charset", "502")]
    [InlineData(HttpStatusCode.OK, "utf-7", "could not be read")]
    [InlineData(HttpStatusCode.BadGateway, "utf-7", "502")]
    public async Task BodyInACharacterSetThisDeviceCannotRead_ThrowsApiException(
        HttpStatusCode status, string charset, string expected)
    {
        var handler = new RecordingHandler(_ =>
        {
            var response = new HttpResponseMessage(status) { Content = new ByteArrayContent("{}"u8.ToArray()) };
            response.Content.Headers.TryAddWithoutValidation("Content-Type", $"application/json; charset={charset}");
            return response;
        });
        var api = new WidgetApi(new HttpClient(handler), new ApiEndpoint { BaseAddress = new Uri("https://host.example/") });

        var ex = await Assert.ThrowsAsync<ApiException>(() => api.GetWidgetAsync());

        Assert.Equal(status, ex.StatusCode);
        Assert.Contains(expected, ex.Message);
    }

    private sealed class CancellableApi(HttpClient http, ApiEndpoint endpoint) : ApiClientBase(http, endpoint)
    {
        public Task<Widget> GetAsync(CancellationToken cancellationToken) =>
            GetAsync("/widgets/1", TestJsonContext.Default.Widget, cancellationToken);
    }

    [Fact]
    public void Endpoint_Unconfigured_ThrowsClearError()
    {
        var endpoint = new ApiEndpoint();

        Assert.False(endpoint.IsConfigured);
        Assert.Throws<InvalidOperationException>(() => endpoint.Resolve("/x"));
    }
}

public class LoopbackAuthBrowserTests
{
    private const string Authorize = "https://login.example/authorize?x=1";

    [Fact]
    public async Task Session_CompletesWithTheRedirectThatCarriesItsState()
    {
        Uri? opened = null;
        var browser = new LoopbackAuthBrowser(address => opened = address);
        await using var session = await browser.BeginAsync();

        var waiting = session.OpenAndWaitAsync(Authorize, "xyz");
        using var http = new HttpClient();
        var page = await http.GetAsync(session.RedirectUri + "?code=abc%20123&state=xyz");
        var result = await waiting;

        Assert.Equal(Authorize, opened!.AbsoluteUri);
        Assert.Matches(@"^http://127\.0\.0\.1:\d+/callback$", session.RedirectUri);
        Assert.Equal("abc 123", result["code"]);
        Assert.Equal("xyz", result["STATE"]);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var html = await page.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains(WebUtility.HtmlEncode(ClientStrings.BrowserReturnToApp), html);
        Assert.DoesNotContain("signed in", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Session_IgnoresRequestsWithoutItsState_AndKeepsWaiting()
    {
        var browser = new LoopbackAuthBrowser(_ => { });
        await using var session = await browser.BeginAsync();

        var waiting = session.OpenAndWaitAsync(Authorize, "real-state");
        using var http = new HttpClient();

        var forgedError = await http.GetAsync(session.RedirectUri + "?error=account_disabled");
        var wrongState = await http.GetAsync(session.RedirectUri + "?code=stolen&state=other");
        var wrongMethod = await http.PostAsync(session.RedirectUri + "?code=x&state=real-state", null);

        Assert.Equal(HttpStatusCode.BadRequest, forgedError.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, wrongState.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, wrongMethod.StatusCode);
        Assert.False(waiting.IsCompleted);

        await http.GetAsync(session.RedirectUri + "?error=not_allowed&state=real-state");
        Assert.Equal("not_allowed", (await waiting)["error"]);
    }

    [Theory]
    [InlineData("file:///C:/Windows/System32/calc.exe")]
    [InlineData(@"\\host\share\tool.exe")]
    [InlineData("calc.exe")]
    [InlineData("search-ms:query=x")]
    [InlineData("http://not-local.example.com/authorize")]
    [InlineData("")]
    public async Task Session_RefusesToOpenAnythingButASecureWebAddress(string address)
    {
        var opened = false;
        var browser = new LoopbackAuthBrowser(_ => opened = true);
        await using var session = await browser.BeginAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => session.OpenAndWaitAsync(address, "s"));
        Assert.False(opened);
    }

    [Fact]
    public async Task Session_AllowsLoopbackHttpForLocalDevelopment()
    {
        Uri? opened = null;
        var browser = new LoopbackAuthBrowser(address => opened = address, TimeSpan.FromMilliseconds(50));
        await using var session = await browser.BeginAsync();

        await Assert.ThrowsAsync<TimeoutException>(() => session.OpenAndWaitAsync("http://localhost:5080/auth", "s"));
        Assert.Equal("http://localhost:5080/auth", opened!.AbsoluteUri);
    }

    [Fact]
    public async Task Session_NoRedirectInTime_TimesOut()
    {
        var browser = new LoopbackAuthBrowser(_ => { }, TimeSpan.FromMilliseconds(200));
        await using var session = await browser.BeginAsync();

        await Assert.ThrowsAsync<TimeoutException>(() => session.OpenAndWaitAsync(Authorize, "s"));
    }

    [Fact]
    public void Session_ByDefault_WaitsAsLongAsTheLongestHostedSignIn() =>
        Assert.Equal(TimeSpan.FromMinutes(30), LoopbackAuthBrowser.DefaultTimeout);

    [Fact]
    public async Task Session_ARedirectAfterTheAppStoppedWaiting_IsToldTheSignInEnded()
    {
        var browser = new LoopbackAuthBrowser(_ => { }, TimeSpan.FromMilliseconds(100));
        var session = await browser.BeginAsync();
        var redirectUri = session.RedirectUri;
        await Assert.ThrowsAsync<TimeoutException>(() => session.OpenAndWaitAsync(Authorize, "s"));

        using var http = new HttpClient();
        var late = await http.GetAsync(redirectUri + "?code=abc&state=s", TestContext.Current.CancellationToken);
        var later = await http.GetAsync(redirectUri + "?code=abc&state=s", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Gone, late.StatusCode);
        Assert.Equal(HttpStatusCode.Gone, later.StatusCode);
        var html = await late.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains(WebUtility.HtmlEncode(ClientStrings.BrowserSignInEnded), html);
        Assert.Contains(WebUtility.HtmlEncode(ClientStrings.BrowserStartAgain), html);

        await session.DisposeAsync();

        await Assert.ThrowsAsync<HttpRequestException>(
            () => http.GetAsync(redirectUri + "?code=abc&state=s", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Sessions_UseDifferentPorts()
    {
        var browser = new LoopbackAuthBrowser(_ => { });
        await using var first = await browser.BeginAsync();
        await using var second = await browser.BeginAsync();

        Assert.NotEqual(first.RedirectUri, second.RedirectUri);
    }
}

public class DeviceTimeZoneTests
{
    private static DateTime Utc(int year, int month, int day, int hour, int minute = 0) =>
        new(year, month, day, hour, minute, 0, DateTimeKind.Utc);

    [Fact]
    public void GetIanaId_ReturnsAnIanaIdForIanaAndWindowsZones()
    {
        Assert.Equal("Africa/Johannesburg", DeviceTimeZone.GetIanaId(TimeZoneInfo.FindSystemTimeZoneById("Africa/Johannesburg")));
        Assert.Equal("Africa/Johannesburg", DeviceTimeZone.GetIanaId(TimeZoneInfo.FindSystemTimeZoneById("South Africa Standard Time")));
        Assert.NotNull(DeviceTimeZone.GetIanaId());
    }

    [Fact]
    public void StartOfDayUtc_OrdinaryDay_IsLocalMidnight()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Africa/Johannesburg");

        Assert.Equal(Utc(2026, 11, 15, 22), DeviceTimeZone.StartOfDayUtc(new DateOnly(2026, 11, 16), zone));
    }

    [Fact]
    public void StartOfDayUtc_MidnightSkippedByDaylightSaving_IsTheFirstInstantThatExists()
    {
        // Egypt moves its clocks from 00:00 to 01:00 on the last Friday of April.
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Africa/Cairo");
        var day = new DateOnly(2027, 4, 30);
        Assert.True(zone.IsInvalidTime(day.ToDateTime(TimeOnly.MinValue)));

        var start = DeviceTimeZone.StartOfDayUtc(day, zone);

        Assert.Equal(Utc(2027, 4, 29, 22), start);
        Assert.Equal(DateTimeKind.Utc, start.Kind);
    }

    [Fact]
    public void StartOfDayUtc_MidnightRepeated_IsTheEarlierOne()
    {
        // The Azores turn their clocks back from 01:00 to 00:00, so midnight happens twice.
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Atlantic/Azores");
        var day = new DateOnly(2026, 10, 25);
        Assert.True(zone.IsAmbiguousTime(day.ToDateTime(TimeOnly.MinValue)));

        Assert.Equal(Utc(2026, 10, 25, 0), DeviceTimeZone.StartOfDayUtc(day, zone));
    }
}

public class SecureStoreTests
{
    public static TheoryData<string> Stores => new() { "memory", "file" };

    private static readonly string ApplicationName = $"bloop-tests-{Guid.NewGuid():N}";

    private static string ApplicationDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ApplicationName);

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task SetGetRemove_RoundTrips(string kind)
    {
        ISecureStore store = kind == "file" ? new FileSecureStore(ApplicationName) : new InMemorySecureStore();

        Assert.Null(await store.GetAsync("session"));

        await store.SetAsync("session", "first");
        await store.SetAsync("session", "second éè \U0001F512");
        await store.SetAsync("other/key:with odd chars", "x");

        Assert.Equal("second éè \U0001F512", await store.GetAsync("session"));
        Assert.Equal("x", await store.GetAsync("other/key:with odd chars"));

        await store.RemoveAsync("session");
        await store.RemoveAsync("never-set");

        Assert.Null(await store.GetAsync("session"));
        Assert.Equal("x", await store.GetAsync("other/key:with odd chars"));

        if (Directory.Exists(ApplicationDirectory))
            Directory.Delete(ApplicationDirectory, recursive: true);
    }

    [Fact]
    public async Task FileStore_FileIsReadableOnlyByTheUser()
    {
        if (OperatingSystem.IsWindows())
            return;

        var name = $"bloop-tests-{Guid.NewGuid():N}";
        await new FileSecureStore(name).SetAsync("k", "v");

        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), name, "store");
        var file = Directory.GetFiles(directory).Single();

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(directory));

        await new FileSecureStore(name).SetAsync("k", "replaced");
        Assert.Equal("replaced", await new FileSecureStore(name).GetAsync("k"));
        Assert.Single(Directory.GetFiles(directory));
        Directory.Delete(Path.GetDirectoryName(directory)!, recursive: true);
    }

    [Fact]
    public async Task ReplacingAFile_ThatFailsPartWay_LeavesTheOldValueWhole_AndNothingBehind()
    {
        var directory = Directory.CreateTempSubdirectory("bloop-tests-").FullName;
        var path = Path.Combine(directory, "session");
        await DesktopSecureStore.ReplaceFileAsync(path, stream => stream.WriteAsync("old value"u8.ToArray()).AsTask());

        await Assert.ThrowsAsync<IOException>(() => DesktopSecureStore.ReplaceFileAsync(path, async stream =>
        {
            await stream.WriteAsync("half of the new"u8.ToArray());
            throw new IOException("The disk went away");
        }));

        Assert.Equal("old value", await File.ReadAllTextAsync(path));
        Assert.Equal([path], Directory.GetFiles(directory));

        await DesktopSecureStore.ReplaceFileAsync(path, stream => stream.WriteAsync("new value"u8.ToArray()).AsTask());

        Assert.Equal("new value", await File.ReadAllTextAsync(path));
        Assert.Equal([path], Directory.GetFiles(directory));
        Directory.Delete(directory, recursive: true);
    }
}
