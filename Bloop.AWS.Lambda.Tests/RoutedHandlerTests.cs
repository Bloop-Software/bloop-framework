using Amazon.Lambda.APIGatewayEvents;
using Bloop.AWS.Lambda.Routing;
using Bloop.WebApi;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Bloop.AWS.Lambda.Tests;

public class RoutedHandlerTests
{
    private sealed record CreateItem(string Name, int Quantity);

    private sealed record ItemQuery(
        int Page = 1, string? Tag = null, string[]? Labels = null, DayOfWeek[]? Days = null, int[]? Sizes = null);

    private sealed class Marker(string value)
    {
        public string Value { get; } = value;
    }

    private sealed class ItemsHandler : RoutedHandler
    {
        public override void ConfigureServices(IServiceCollection services, IConfiguration configuration) =>
            services.AddSingleton(new Marker("items"));

        protected override void MapRoutes(RouteBuilder routes)
        {
            routes.Get("/items", request =>
            {
                var query = request.BindQuery<ItemQuery>();
                return Task.FromResult(ApiResult.Ok(new { query.Page, query.Tag, query.Labels, query.Days, query.Sizes }));
            });

            routes.Get("/items/{id}", request =>
            {
                var caller = request.Services.GetRequiredService<IRequestContext>();
                return Task.FromResult(ApiResult.Ok(new
                {
                    Id = request.RouteGuid("id"),
                    Marker = request.Services.GetRequiredService<Marker>().Value,
                    Agent = caller.UserAgent,
                    Ip = caller.IpAddress,
                }));
            });

            routes.Post<CreateItem>("/items", (_, body) =>
                Task.FromResult(ApiResult.Created(new { body.Name, body.Quantity })));

            routes.Get("/items/callback", _ =>
                Task.FromResult(ApiResult.Redirect("myapp://done?code=1")));

            routes.Get("/items/health", _ =>
                Task.FromResult(ApiResult.Content(HttpStatusCode.OK, "text/plain", "ok")));

            routes.Get("/items/cookie", request =>
                Task.FromResult(ApiResult.Ok(new { Value = request.Cookie("pick") })
                    .WithCookie("pick=new; Path=/; HttpOnly")));

            routes.Get("/items/teapot", _ =>
                throw new WebApiException((HttpStatusCode)418, "I am a teapot"));

            routes.Get("/items/boom", _ => throw new InvalidOperationException("secret detail"));

            routes.Get("/items/full", _ =>
                throw new WebApiException(HttpStatusCode.Conflict, "item_full", "The item is full"));

            routes.Get("/items/slow", async request =>
            {
                await Task.Delay(TimeSpan.FromSeconds(30), request.CancellationToken);
                return ApiResult.NoContent();
            });

            routes.Delete("/items/{id}", _ => Task.FromResult(ApiResult.NoContent()));

            routes.Get("/items/named/{name}", request =>
                Task.FromResult(ApiResult.Ok(new { Name = request.Route("name") })));
        }
    }

    private sealed class OtherHandler : RoutedHandler
    {
        public override void ConfigureServices(IServiceCollection services, IConfiguration configuration) =>
            services.AddSingleton(new Marker("other"));

        protected override void MapRoutes(RouteBuilder routes) =>
            routes.Get("/other", request => Task.FromResult(
                ApiResult.Ok(new { Marker = request.Services.GetRequiredService<Marker>().Value })));
    }

    internal static GatewayEvent Event(string method, string path, string? body = null,
        Dictionary<string, string>? query = null, Dictionary<string, string>? headers = null) => new()
        {
            RawPath = path,
            Body = body,
            QueryStringParameters = query,
            Headers = headers,
            RequestContext = new GatewayRequestContext
            {
                Http = new GatewayRequestHttp { Method = method, Path = path, SourceIp = "203.0.113.9" },
            },
        };

    private static Task<APIGatewayHttpApiV2ProxyResponse> Send(RoutedHandler handler, GatewayEvent request,
        TestLambdaContext? context = null) =>
        handler.Handle(request, context ?? new TestLambdaContext());

    private static JsonElement Json(APIGatewayHttpApiV2ProxyResponse response) =>
        JsonDocument.Parse(response.Body).RootElement;

    [Fact]
    public async Task Handle_GetWithRouteValue_ReturnsCamelCaseJsonAndDescribesTheCaller()
    {
        var id = Guid.NewGuid();

        var response = await Send(new ItemsHandler(),
            Event("GET", $"/items/{id}", headers: new() { ["user-agent"] = "tests/1.0" }));

        Assert.Equal(200, response.StatusCode);
        Assert.Equal("application/json", response.Headers["Content-Type"]);
        Assert.Equal(id, Json(response).GetProperty("id").GetGuid());
        Assert.Equal("items", Json(response).GetProperty("marker").GetString());
        Assert.Equal("tests/1.0", Json(response).GetProperty("agent").GetString());
        Assert.Equal("203.0.113.9", Json(response).GetProperty("ip").GetString());
    }

    [Fact]
    public async Task Handle_QueryString_IsBound()
    {
        var response = await Send(new ItemsHandler(),
            Event("GET", "/items", query: new() { ["page"] = "3", ["tag"] = "x" }));

        Assert.Equal(3, Json(response).GetProperty("page").GetInt32());
        Assert.Equal("x", Json(response).GetProperty("tag").GetString());
    }

    [Fact]
    public async Task Handle_RawQueryStringOnly_IsParsed()
    {
        var request = Event("GET", "/items");
        request.RawQueryString = "page=4&tag=a%20b+c";

        var response = await Send(new ItemsHandler(), request);

        Assert.Equal(4, Json(response).GetProperty("page").GetInt32());
        Assert.Equal("a b c", Json(response).GetProperty("tag").GetString());
    }

    [Fact]
    public async Task Handle_EncodedCommaInAListValue_DoesNotSplitIt()
    {
        var request = Event("GET", "/items", query: new() { ["labels"] = "a,b,c,d" });
        request.RawQueryString = "labels=a%2Cb&labels=c,d";

        var response = await Send(new ItemsHandler(), request);

        Assert.Equal(
            ["a,b", "c", "d"],
            Json(response).GetProperty("labels").EnumerateArray().Select(label => label.GetString()));
    }

    [Theory]
    [InlineData("days=1%2C2&sizes=10%2C20")]
    [InlineData("days=1,2&sizes=10,20")]
    [InlineData("days=1&days=2&sizes=10&sizes=20")]
    [InlineData("days=Monday%2cTuesday&sizes=10%2c20")]
    public async Task Handle_ListOfAnythingButText_IsSplitOnEncodedCommasToo(string query)
    {
        var request = Event("GET", "/items");
        request.RawQueryString = query;

        var response = await Send(new ItemsHandler(), request);

        Assert.Equal(200, response.StatusCode);
        Assert.Equal([1, 2], Json(response).GetProperty("days").EnumerateArray().Select(day => day.GetInt32()));
        Assert.Equal([10, 20], Json(response).GetProperty("sizes").EnumerateArray().Select(size => size.GetInt32()));
    }

    [Fact]
    public async Task Handle_ListWithOnlyDecodedParameters_IsSplitOnCommas()
    {
        var response = await Send(new ItemsHandler(), Event("GET", "/items", query: new() { ["labels"] = "a,b" }));

        Assert.Equal(["a", "b"], Json(response).GetProperty("labels").EnumerateArray().Select(label => label.GetString()));
    }

    [Fact]
    public async Task Handle_PostBody_IsDeserialised()
    {
        var response = await Send(new ItemsHandler(),
            Event("POST", "/items", """{"name":"Widget","quantity":2}"""));

        Assert.Equal(201, response.StatusCode);
        Assert.Equal("Widget", Json(response).GetProperty("name").GetString());
    }

    [Fact]
    public async Task Handle_Base64Body_IsDecoded()
    {
        var request = Event("POST", "/items",
            Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"name":"Encoded","quantity":1}""")));
        request.IsBase64Encoded = true;

        var response = await Send(new ItemsHandler(), request);

        Assert.Equal("Encoded", Json(response).GetProperty("name").GetString());
    }

    [Theory]
    [InlineData(null, "Request body is required")]
    [InlineData("{not json", "Invalid request body")]
    [InlineData("""{"quantity":2}""", "Invalid request body")]
    [InlineData("""{"name":null,"quantity":2}""", "Invalid request body")]
    public async Task Handle_BadBody_Returns400(string? body, string detail)
    {
        var response = await Send(new ItemsHandler(), Event("POST", "/items", body));

        Assert.Equal(400, response.StatusCode);
        Assert.Equal(detail, Json(response).GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Handle_InvalidRouteGuid_Returns400()
    {
        var response = await Send(new ItemsHandler(), Event("GET", "/items/not-a-guid"));

        Assert.Equal(400, response.StatusCode);
    }

    [Fact]
    public async Task Handle_Redirect_SetsLocationWithoutBody()
    {
        var response = await Send(new ItemsHandler(), Event("GET", "/items/callback"));

        Assert.Equal(302, response.StatusCode);
        Assert.Equal("myapp://done?code=1", response.Headers["Location"]);
        Assert.Null(response.Body);
    }

    [Fact]
    public async Task Handle_Content_UsesGivenContentType()
    {
        var response = await Send(new ItemsHandler(), Event("GET", "/items/health"));

        Assert.Equal("text/plain", response.Headers["Content-Type"]);
        Assert.Equal("ok", response.Body);
    }

    [Fact]
    public async Task Handle_CookiesOfAV2Event_AreRead_AndCookiesSetAreReturnedApartFromTheHeaders()
    {
        var request = Event("GET", "/items/cookie");
        request.Cookies = ["other=1", "pick=chosen"];

        var response = await Send(new ItemsHandler(), request);

        Assert.Equal("chosen", Json(response).GetProperty("value").GetString());
        Assert.Equal(["pick=new; Path=/; HttpOnly"], response.Cookies);
        Assert.DoesNotContain(response.Headers.Keys, k => k.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("pick=chosen", "chosen")]
    [InlineData("other=1; pick=chosen; last=2", "chosen")]
    [InlineData("picked=no; pick=", "")]
    [InlineData("other=1", null)]
    public async Task Handle_CookieHeaderOfAV1Event_IsReadWhenThereAreNoV2Cookies(string header, string? expected)
    {
        var response = await Send(new ItemsHandler(), Event("GET", "/items/cookie", headers: new() { ["Cookie"] = header }));

        Assert.Equal(expected, Json(response).GetProperty("value").GetString());
    }

    [Fact]
    public async Task Handle_NoCookiesSet_LeavesTheResponsesCookiesOut()
    {
        var response = await Send(new ItemsHandler(), Event("GET", "/items/health"));

        Assert.Null(response.Cookies);
    }

    [Fact]
    public async Task Handle_NoContent_Returns204()
    {
        var response = await Send(new ItemsHandler(), Event("DELETE", $"/items/{Guid.NewGuid()}"));

        Assert.Equal(204, response.StatusCode);
        Assert.Null(response.Body);
    }

    [Theory]
    [InlineData("/missing")]
    [InlineData("/x/items/health")]
    [InlineData("/items/health/items/health")]
    public async Task Handle_UnknownOrPrefixedPath_Returns404(string path)
    {
        var response = await Send(new ItemsHandler(), Event("GET", path));

        Assert.Equal(404, response.StatusCode);
        Assert.Equal("Not found", Json(response).GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Handle_EmulatorAndStagePrefixes_AreAccepted()
    {
        var emulated = await Send(new ItemsHandler(), Event("GET", "/execute-api/abc123/$default/items/health"));

        var staged = Event("GET", "/prod/items/health");
        staged.RequestContext!.Stage = "prod";

        Assert.Equal(200, emulated.StatusCode);
        Assert.Equal(200, (await Send(new ItemsHandler(), staged)).StatusCode);
    }

    [Fact]
    public async Task Handle_EncodedPath_IsDecodedOncePerSegment()
    {
        var named = await Send(new ItemsHandler(), Event("GET", "/items/named/a%2Fb%20c%2525"));
        var literal = await Send(new ItemsHandler(), Event("GET", "/items/%68ealth"));

        Assert.Equal("a/b c%25", Json(named).GetProperty("name").GetString());
        Assert.Equal(200, literal.StatusCode);
    }

    [Fact]
    public async Task Handle_WrongMethod_Returns405()
    {
        var response = await Send(new ItemsHandler(), Event("PATCH", "/items"));

        Assert.Equal(405, response.StatusCode);
    }

    [Fact]
    public async Task Handle_WebApiException_ReturnsItsStatusAndDetail()
    {
        var response = await Send(new ItemsHandler(), Event("GET", "/items/teapot"));

        Assert.Equal(418, response.StatusCode);
        Assert.Equal("I am a teapot", Json(response).GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Handle_UnhandledException_Returns500WithoutLeakingDetail()
    {
        var response = await Send(new ItemsHandler(), Event("GET", "/items/boom"));

        Assert.Equal(500, response.StatusCode);
        Assert.Equal("An error occurred", Json(response).GetProperty("detail").GetString());
        Assert.Equal("server_error", Json(response).GetProperty("code").GetString());
        Assert.DoesNotContain("secret detail", response.Body);
    }

    [Fact]
    public async Task Handle_WebApiExceptionWithACode_ReturnsTheCodeBesideTheDetail()
    {
        var response = await Send(new ItemsHandler(), Event("GET", "/items/full"));

        Assert.Equal(409, response.StatusCode);
        Assert.Equal("item_full", Json(response).GetProperty("code").GetString());
        Assert.Equal("The item is full", Json(response).GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Handle_UnknownRoute_ReportsTheNotFoundCode()
    {
        var response = await Send(new ItemsHandler(), Event("GET", "/nowhere"));

        Assert.Equal("not_found", Json(response).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Handle_InvocationAboutToRunOutOfTime_IsCancelled()
    {
        var response = await Send(new ItemsHandler(), Event("GET", "/items/slow"),
            new TestLambdaContext { RemainingTime = TimeSpan.FromSeconds(2.2) });

        Assert.Equal(503, response.StatusCode);
    }

    [Fact]
    public async Task Handle_InvocationStartedWithLittleTimeLeft_IsStillCancelledBeforeTheDeadline()
    {
        var response = await Send(new ItemsHandler(), Event("GET", "/items/slow"),
            new TestLambdaContext { RemainingTime = TimeSpan.FromSeconds(1.5) });

        Assert.Equal(503, response.StatusCode);
    }

    [Theory]
    [InlineData(30_000, 29_000)]
    [InlineData(2_500, 1_500)]
    [InlineData(2_000, 1_000)]
    [InlineData(1_500, 750)]
    [InlineData(400, 200)]
    [InlineData(0, 0)]
    [InlineData(-100, 0)]
    public void TimeUntilCancelled_KeepsBackASecond_OrHalfOfAShortRemainder(int remainingMs, int expectedMs)
    {
        Assert.Equal(
            TimeSpan.FromMilliseconds(expectedMs),
            LambdaHost.TimeUntilCancelled(TimeSpan.FromMilliseconds(remainingMs)));
    }

    [Fact]
    public async Task HandleAsync_CallerCancels_IsCancelled()
    {
        using var cancelled = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        var response = await new ItemsHandler().HandleAsync(
            Event("GET", "/items/slow"), new TestLambdaContext(), cancelled.Token);

        Assert.Equal(503, response.StatusCode);
    }

    [Fact]
    public async Task Handle_V1Event_UsesTopLevelMethodAndPath()
    {
        var request = new GatewayEvent { Path = "/items/health", HttpMethod = "GET" };

        var response = await Send(new ItemsHandler(), request);

        Assert.Equal(200, response.StatusCode);
    }

    private sealed class TwiceMappedHandler : RoutedHandler
    {
        protected override void MapRoutes(RouteBuilder routes) => routes
            .Get("/twice/{id}", _ => Task.FromResult(ApiResult.NoContent()))
            .Get("/twice/{name}", _ => Task.FromResult(ApiResult.NoContent()));
    }

    [Fact]
    public void RouteKeys_AreWhatTheHandlerMaps_InTheFormTheGatewayUses()
    {
        var keys = new ItemsHandler().RouteKeys;

        Assert.Contains("GET /items/{id}", keys);
        Assert.Contains("POST /items", keys);
        Assert.Equal(keys.Count, keys.Distinct().Count());
    }

    [Fact]
    public void UseServices_RouteMappedTwice_FailsAsTheHandlerStarts()
    {
        var services = new ServiceCollection().AddLogging().AddLambdaHostServices().BuildServiceProvider();

        var ex = Assert.Throws<InvalidOperationException>(() => new TwiceMappedHandler().UseServices(services));

        Assert.Contains("already mapped", ex.Message);
    }

    [Fact]
    public async Task Handle_RouteMappedTwice_IsNeverServed()
    {
        var response = await Send(new TwiceMappedHandler(), Event("GET", "/twice/1"));

        Assert.Equal(500, response.StatusCode);
    }

    [Fact]
    public async Task Handle_DifferentHandlerTypes_GetSeparateServiceProviders()
    {
        var items = await Send(new ItemsHandler(), Event("GET", $"/items/{Guid.NewGuid()}"));
        var other = await Send(new OtherHandler(), Event("GET", "/other"));

        Assert.Equal("items", Json(items).GetProperty("marker").GetString());
        Assert.Equal("other", Json(other).GetProperty("marker").GetString());
    }

    [Fact]
    public async Task Handle_HostSuppliedContainer_IsUsedInsteadOfTheHandlersOwn()
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddLambdaHostServices()
            .AddSingleton(new Marker("from host"))
            .BuildServiceProvider();
        var handler = new OtherHandler();
        handler.UseServices(services);

        var response = await Send(handler, Event("GET", "/other"));

        Assert.Equal("from host", Json(response).GetProperty("marker").GetString());
    }

    [Fact]
    public async Task Handle_ConcurrentRequestsOnOneInstance_KeepTheirOwnState()
    {
        var handler = new ItemsHandler();
        var ids = Enumerable.Range(0, 50).Select(_ => Guid.NewGuid()).ToList();

        var responses = await Task.WhenAll(ids.Select(id => Send(handler,
            Event("GET", $"/items/{id}", headers: new() { ["user-agent"] = id.ToString() }))));

        Assert.All(responses.Zip(ids), pair =>
        {
            Assert.Equal(pair.Second, Json(pair.First).GetProperty("id").GetGuid());
            Assert.Equal(pair.Second.ToString(), Json(pair.First).GetProperty("agent").GetString());
        });
    }

    private sealed class FakeAuthenticator : IBearerAuthenticator
    {
        public const string ValidToken = "valid-token";
        public static readonly Guid UserId = Guid.NewGuid();

        public int Calls { get; private set; }

        public Task<ClaimsPrincipal> AuthenticateAsync(string bearerToken, CancellationToken cancellationToken = default)
        {
            Calls++;

            if (bearerToken != ValidToken)
                throw new WebApiException(HttpStatusCode.Unauthorized, "Invalid token");

            return Task.FromResult(new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", UserId.ToString())], "test")));
        }
    }

    private sealed class SecureHandler : RoutedHandler
    {
        public static readonly FakeAuthenticator Authenticator = new();

        public override void ConfigureServices(IServiceCollection services, IConfiguration configuration) =>
            services.AddSingleton<IBearerAuthenticator>(Authenticator);

        protected override void MapRoutes(RouteBuilder routes) =>
            routes.Get("/secure", async request =>
            {
                await request.RequirePrincipalAsync();
                return ApiResult.Ok(new { UserId = await request.RequireUserIdAsync() });
            });
    }

    private sealed class UnprotectedHostHandler : RoutedHandler
    {
        protected override void MapRoutes(RouteBuilder routes) =>
            routes.Get("/secure", async request => ApiResult.Ok(new { UserId = await request.RequireUserIdAsync() }));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Basic abc")]
    [InlineData("Bearer wrong-token")]
    public async Task Handle_ProtectedRouteWithoutValidToken_Returns401(string? authorization)
    {
        var headers = authorization == null ? null : new Dictionary<string, string> { ["authorization"] = authorization };

        var response = await Send(new SecureHandler(), Event("GET", "/secure", headers: headers));

        Assert.Equal(401, response.StatusCode);
    }

    [Fact]
    public async Task Handle_ProtectedRouteWithToken_AuthenticatesOncePerRequest()
    {
        var before = SecureHandler.Authenticator.Calls;

        var response = await Send(new SecureHandler(), Event("GET", "/secure",
            headers: new() { ["Authorization"] = $"bearer {FakeAuthenticator.ValidToken}" }));

        Assert.Equal(200, response.StatusCode);
        Assert.Equal(FakeAuthenticator.UserId, Json(response).GetProperty("userId").GetGuid());
        Assert.Equal(before + 1, SecureHandler.Authenticator.Calls);
    }

    [Fact]
    public async Task Handle_ProtectedRouteWithNoAuthenticatorRegistered_FailsClosed()
    {
        var response = await Send(new UnprotectedHostHandler(), Event("GET", "/secure",
            headers: new() { ["authorization"] = "Bearer anything" }));

        Assert.Equal(500, response.StatusCode);
    }
}
