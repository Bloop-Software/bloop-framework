using Bloop.AWS.Lambda.LocalHost;
using Bloop.AWS.Lambda.Routing;
using Bloop.WebApi;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace Bloop.AWS.Lambda.Tests;

public class LocalHostTests : IAsyncLifetime
{
    private sealed record Note(string Text);

    private sealed class Shared
    {
        public string Value => "shared container";
    }

    private sealed class NotesHandler : RoutedHandler
    {
        public override void ConfigureServices(IServiceCollection services, IConfiguration configuration) =>
            services.AddSingleton(new Shared());

        protected override void MapRoutes(RouteBuilder routes)
        {
            routes.Get("/notes/{id}", request => Task.FromResult(ApiResult.Ok(new
            {
                Id = request.Route("id"),
                Search = request.Query.GetValueOrDefault("q"),
                Agent = request.Services.GetRequiredService<IRequestContext>().UserAgent,
                Shared = request.Services.GetRequiredService<Shared>().Value,
            })));

            routes.Post<Note>("/notes", (_, note) => Task.FromResult(ApiResult.Created(note)));

            routes.Post("/notes/upload", request => Task.FromResult(ApiResult.Ok(new
            {
                request.Gateway.IsBase64Encoded,
                Bytes = Convert.FromBase64String(request.Gateway.Body!).Length,
            })));

            routes.Get("/notes/go", _ => Task.FromResult(ApiResult.Redirect("https://example.com/next")));
        }
    }

    private sealed class Ticks
    {
        public int Count;
    }

    private sealed class TickHandler : ScheduledHandler
    {
        public override void ConfigureServices(IServiceCollection services, IConfiguration configuration) =>
            services.AddSingleton<Ticks>();

        protected override Task RunAsync(IServiceProvider services, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref services.GetRequiredService<Ticks>().Count);
            return Task.CompletedTask;
        }
    }

    private IHost _host = null!;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        var notes = new NotesHandler();
        var configuration = new ConfigurationBuilder().Build();

        // Kestrel rather than the test server, as self-hosted deployments run on it and the
        // test server reports neither the request target as sent nor a body size limit.
        _host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseKestrel()
                .UseUrls("http://127.0.0.1:0")
                .ConfigureServices(services => services
                    .AddRouting()
                    .AddLambdaHandler(notes, configuration)
                    .AddScheduledLambda(new TickHandler(), configuration, "tick", TimeSpan.FromMilliseconds(40)))
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(endpoints => endpoints.MapLambda("/notes", "notes-api", notes));
                }))
            .StartAsync();

        var address = _host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!;
        _client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(address.Addresses.Single()),
        };
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task Get_PassesPathQueryAndHeaders_AndUsesTheHostsContainer()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/notes/42?q=hello%20world");
        request.Headers.UserAgent.ParseAdd("local-tests/1.0");

        var response = await _client.SendAsync(request);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("42", json.GetProperty("id").GetString());
        Assert.Equal("hello world", json.GetProperty("search").GetString());
        Assert.Equal("local-tests/1.0", json.GetProperty("agent").GetString());
        Assert.Equal("shared container", json.GetProperty("shared").GetString());
    }

    [Fact]
    public async Task Get_EncodedSegment_IsDecodedExactlyOnce()
    {
        var json = await _client.GetFromJsonAsync<JsonElement>("/notes/50%2525");

        Assert.Equal("50%25", json.GetProperty("id").GetString());
    }

    [Fact]
    public async Task Get_EncodedSlash_StaysInsideItsSegment()
    {
        var json = await _client.GetFromJsonAsync<JsonElement>("/notes/a%2Fb%20c");

        Assert.Equal("a/b c", json.GetProperty("id").GetString());
    }

    [Fact]
    public async Task Post_ForwardsJsonBody()
    {
        var response = await _client.PostAsJsonAsync("/notes", new Note("remember"));
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("remember", json.GetProperty("text").GetString());
    }

    [Fact]
    public async Task Post_ChunkedBodyWithoutContentLength_IsStillRead()
    {
        var content = new StreamContent(new MemoryStream("""{"text":"streamed"}"""u8.ToArray()));
        content.Headers.ContentType = new("application/json");
        var request = new HttpRequestMessage(HttpMethod.Post, "/notes") { Content = content };
        request.Headers.TransferEncodingChunked = true;

        var response = await _client.SendAsync(request);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal("streamed", json.GetProperty("text").GetString());
    }

    [Fact]
    public async Task Post_BinaryBody_ArrivesBase64Encoded()
    {
        var bytes = new byte[] { 0xFF, 0x00, 0xFE, 0x80, 0x01 };
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new("application/octet-stream");

        var response = await _client.PostAsync("/notes/upload", content);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.True(json.GetProperty("isBase64Encoded").GetBoolean());
        Assert.Equal(bytes.Length, json.GetProperty("bytes").GetInt32());
    }

    [Fact]
    public async Task Post_BodyLargerThanLambdaAccepts_IsRefusedWith413()
    {
        var content = new ByteArrayContent(new byte[LambdaHostingExtensions.MaxRequestBodySize + 1]);
        content.Headers.ContentType = new("application/octet-stream");
        // Refused on its declared length, so the answer arrives before the body is sent.
        var request = new HttpRequestMessage(HttpMethod.Post, "/notes/upload") { Content = content };
        request.Headers.ExpectContinue = true;

        var response = await _client.SendAsync(request);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal("The request body is too large", json.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Post_ChunkedBodyLargerThanLambdaAccepts_IsRefusedWith413()
    {
        var content = new StreamContent(new MemoryStream(new byte[LambdaHostingExtensions.MaxRequestBodySize + 1]));
        content.Headers.ContentType = new("application/octet-stream");
        var request = new HttpRequestMessage(HttpMethod.Post, "/notes/upload") { Content = content };
        request.Headers.TransferEncodingChunked = true;

        var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task Post_BodyAtTheLimit_IsAccepted()
    {
        var content = new ByteArrayContent(new byte[LambdaHostingExtensions.MaxRequestBodySize]);
        content.Headers.ContentType = new("application/octet-stream");

        var response = await _client.PostAsync("/notes/upload", content);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(LambdaHostingExtensions.MaxRequestBodySize, json.GetProperty("bytes").GetInt64());
    }

    [Fact]
    public async Task Redirect_IsReturnedToCaller()
    {
        var response = await _client.GetAsync("/notes/go");

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal("https://example.com/next", response.Headers.Location!.ToString());
    }

    [Fact]
    public async Task UnknownRouteUnderPrefix_Returns404FromHandler()
    {
        var response = await _client.GetAsync("/notes/a/b/c");
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("Not found", json.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task ScheduledHandler_RunsOnTheHostsTimer()
    {
        var ticks = _host.Services.GetRequiredService<Ticks>();

        for (var attempt = 0; attempt < 100 && Volatile.Read(ref ticks.Count) < 2; attempt++)
            await Task.Delay(20);

        Assert.True(Volatile.Read(ref ticks.Count) >= 2);
    }

    [Fact]
    public async Task ScheduledHandler_RunsOnceAsTheHostStarts_WithoutWaitingForItsInterval()
    {
        using var host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(services => services
                    .AddRouting()
                    .AddScheduledLambda(new TickHandler(), new ConfigurationBuilder().Build(), "daily", TimeSpan.FromHours(24)))
                .Configure(_ => { }))
            .StartAsync(TestContext.Current.CancellationToken);

        var ticks = host.Services.GetRequiredService<Ticks>();

        for (var attempt = 0; attempt < 100 && Volatile.Read(ref ticks.Count) < 1; attempt++)
            await Task.Delay(20, TestContext.Current.CancellationToken);

        Assert.Equal(1, Volatile.Read(ref ticks.Count));
        await host.StopAsync(TestContext.Current.CancellationToken);
    }
}
