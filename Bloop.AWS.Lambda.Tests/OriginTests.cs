using Amazon.Lambda.APIGatewayEvents;
using Bloop.AWS.Lambda.Routing;
using Bloop.WebApi;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using System.Text.Json;
using Xunit;

namespace Bloop.AWS.Lambda.Tests;

// An API behind a front that adds a secret to what it passes on: who is refused, and
// whose address a request is taken to come from.
public class OriginTests
{
    private const string Secret = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string GatewaySourceIp = "203.0.113.9";

    private sealed class Resolved
    {
        public int Count;
    }

    private sealed class Lookup
    {
        public Lookup(Resolved resolved) => Interlocked.Increment(ref resolved.Count);
    }

    private sealed class WhoHandler : RoutedHandler
    {
        public int Served;

        public override void ConfigureServices(IServiceCollection services, IConfiguration configuration) =>
            services.AddSingleton<Resolved>().AddScoped<Lookup>();

        protected override void MapRoutes(RouteBuilder routes) =>
            routes.Get("/who", request =>
            {
                Interlocked.Increment(ref Served);
                request.Services.GetRequiredService<Lookup>();
                return Task.FromResult(ApiResult.Ok(new { Ip = request.Services.GetRequiredService<IRequestContext>().IpAddress }));
            });
    }

    private static ServiceProvider Services(WhoHandler handler, params (string Key, string? Value)[] settings)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings.ToDictionary(setting => setting.Key, setting => setting.Value))
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLambdaHostServices();
        handler.ConfigureServices(services, configuration);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static async Task<(APIGatewayHttpApiV2ProxyResponse Response, WhoHandler Handler, ServiceProvider Services)> SendAsync(
        string? secret, Dictionary<string, string>? headers)
    {
        var handler = new WhoHandler();
        var services = secret == null ? Services(handler) : Services(handler, ("Bloop:Origin:Secret", secret));
        handler.UseServices(services);

        var response = await handler.Handle(RoutedHandlerTests.Event("GET", "/who", headers: headers), new TestLambdaContext());
        return (response, handler, services);
    }

    private static string? Ip(APIGatewayHttpApiV2ProxyResponse response) =>
        JsonDocument.Parse(response.Body).RootElement.GetProperty("ip").GetString();

    public static TheoryData<Dictionary<string, string>?> WithoutTheSecret() => new()
    {
        new Dictionary<string, string>(),
        new Dictionary<string, string> { ["X-Origin-Verify"] = "" },
        new Dictionary<string, string> { ["X-Origin-Verify"] = Secret[..^1] },
        new Dictionary<string, string> { ["X-Origin-Verify"] = Secret + "0" },
        new Dictionary<string, string> { ["X-Origin-Verify"] = Secret.ToUpperInvariant() },
        new Dictionary<string, string> { ["X-Viewer-Address"] = "198.51.100.7" },
    };

    [Theory]
    [MemberData(nameof(WithoutTheSecret))]
    public async Task BehindAFront_ARequestThatDoesNotCarryItsSecret_IsRefused_WithNothingResolvedForIt(
        Dictionary<string, string>? headers)
    {
        var (response, handler, services) = await SendAsync(Secret, headers);
        await using var _ = services;

        Assert.Equal(403, response.StatusCode);
        Assert.Equal("forbidden", JsonDocument.Parse(response.Body).RootElement.GetProperty("code").GetString());
        Assert.Equal(0, handler.Served);
        Assert.Equal(0, services.GetRequiredService<Resolved>().Count);
    }

    [Fact]
    public async Task BehindAFront_ARefusal_ComesBeforeTheRouteIsLookedFor()
    {
        var handler = new WhoHandler();
        await using var services = Services(handler, ("Bloop:Origin:Secret", Secret));
        handler.UseServices(services);

        var response = await handler.Handle(RoutedHandlerTests.Event("GET", "/nowhere"), new TestLambdaContext());

        Assert.Equal(403, response.StatusCode);
    }

    [Theory]
    [InlineData("X-Origin-Verify", "X-Viewer-Address", "198.51.100.7", "198.51.100.7")]
    [InlineData("x-origin-verify", "x-viewer-address", "198.51.100.7", "198.51.100.7")]
    [InlineData("x-origin-verify", "x-viewer-address", " 198.51.100.7 ", "198.51.100.7")]
    [InlineData("x-origin-verify", "x-viewer-address", "2001:db8::1:2", "2001:db8::1:2")]
    [InlineData("x-origin-verify", "x-viewer-address", "2001:0DB8:0000:0000:0000:0000:0001:0002", "2001:db8::1:2")]
    public async Task BehindAFront_ARequestThatCarriesItsSecret_IsServed_AsComingFromTheAddressTheFrontStates(
        string secretHeader, string addressHeader, string stated, string expected)
    {
        var (response, handler, services) = await SendAsync(Secret, new() { [secretHeader] = Secret, [addressHeader] = stated });
        await using var _ = services;

        Assert.Equal(200, response.StatusCode);
        Assert.Equal(1, handler.Served);
        Assert.Equal(expected, Ip(response));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("unknown")]
    [InlineData("198.51.100.7, 198.51.100.8")]
    [InlineData("198.51.100.7:46532")]
    public async Task BehindAFront_WithoutAnAddressThatReadsAsOne_TheGatewaysIsKept(string? stated)
    {
        var headers = new Dictionary<string, string> { ["x-origin-verify"] = Secret };
        if (stated != null)
            headers["x-viewer-address"] = stated;

        var (response, _, services) = await SendAsync(Secret, headers);
        await using var __ = services;

        Assert.Equal(200, response.StatusCode);
        Assert.Equal(GatewaySourceIp, Ip(response));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithoutAFront_BothHeadersAreIgnored_AndTheGatewaysAddressIsUsed(bool emptySecret)
    {
        var (response, _, services) = await SendAsync(
            emptySecret ? "" : null,
            new() { ["x-origin-verify"] = Secret, ["x-viewer-address"] = "198.51.100.7" });
        await using var __ = services;

        Assert.Equal(200, response.StatusCode);
        Assert.Equal(GatewaySourceIp, Ip(response));

        var (unmarked, _, others) = await SendAsync(emptySecret ? "" : null, headers: null);
        await using var ___ = others;
        Assert.Equal(200, unmarked.StatusCode);
    }

    [Fact]
    public async Task AHostThatKnowsNothingOfFronts_ServesAsBefore()
    {
        var handler = new WhoHandler();
        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddScoped<RequestContext>();
        collection.AddScoped<IRequestContext>(provider => provider.GetRequiredService<RequestContext>());
        handler.ConfigureServices(collection, new ConfigurationBuilder().Build());
        await using var services = collection.BuildServiceProvider();
        handler.UseServices(services);

        var response = await handler.Handle(
            RoutedHandlerTests.Event("GET", "/who", headers: new() { ["x-viewer-address"] = "198.51.100.7" }), new TestLambdaContext());

        Assert.Equal(200, response.StatusCode);
        Assert.Equal(GatewaySourceIp, Ip(response));
    }

    [Fact]
    public async Task ASecretTooShortToBeOne_StopsTheHostStarting()
    {
        await using var services = Services(new WhoHandler(), ("Bloop:Origin:Secret", "short"));

        var error = await Assert.ThrowsAsync<OptionsValidationException>(
            () => services.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(TestContext.Current.CancellationToken));

        Assert.Contains("Bloop:Origin:Secret must be 32 characters or more", error.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task AFunctionMeantToHaveASecret_DoesNotStartWithoutOne(string? secret)
    {
        await using var services = Services(new WhoHandler(), ("Bloop:Origin:Required", "true"), ("Bloop:Origin:Secret", secret));

        var error = await Assert.ThrowsAsync<OptionsValidationException>(
            () => services.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(TestContext.Current.CancellationToken));

        Assert.Contains("Bloop:Origin:Secret is required", error.Message);
    }

    [Fact]
    public async Task AHostWithItsSecret_OrWithNoFrontAtAll_Starts()
    {
        await using var behind = Services(new WhoHandler(), ("Bloop:Origin:Required", "true"), ("Bloop:Origin:Secret", Secret));
        await using var open = Services(new WhoHandler());

        await behind.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(TestContext.Current.CancellationToken);
        await open.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(TestContext.Current.CancellationToken);

        Assert.Equal(Secret, behind.GetRequiredService<IOptions<OriginOptions>>().Value.Secret);
        Assert.Null(open.GetRequiredService<IOptions<OriginOptions>>().Value.Secret);
    }
}
