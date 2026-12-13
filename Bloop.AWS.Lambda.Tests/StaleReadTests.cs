using Amazon.Lambda.CloudWatchEvents.ScheduledEvents;
using Amazon.Lambda.SQSEvents;
using Bloop.AWS.Lambda.Routing;
using Bloop.WebApi;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using Xunit;

namespace Bloop.AWS.Lambda.Tests;

// Which requests say, at their start, that they may be answered from data a moment old.
public class StaleReadTests
{
    // Resolved by the routes below, so it sees what the scope had been told by then.
    private sealed class FirstLook(IRequestContext request)
    {
        public bool AcceptsStaleReads { get; } = request.AcceptsStaleReads;
    }

    private sealed class NotesHandler : RoutedHandler
    {
        public override void ConfigureServices(IServiceCollection services, IConfiguration configuration) =>
            services.AddScoped<FirstLook>();

        protected override void MapRoutes(RouteBuilder routes)
        {
            routes.Get("/notes", Answer);
            routes.Post("/notes", Answer);
            routes.Put("/notes/{id}", Answer);
            routes.Patch("/notes/{id}", Answer);
            routes.Delete("/notes/{id}", Answer);
            routes.GetThatWrites("/notes/confirm", Answer);
        }

        private static Task<ApiResult> Answer(ApiRequest request) =>
            Task.FromResult(ApiResult.Ok(new { request.Services.GetRequiredService<FirstLook>().AcceptsStaleReads }));
    }

    private sealed class Seen
    {
        public List<bool> AcceptsStaleReads { get; } = [];
    }

    private sealed class NightlyHandler(Seen seen) : ScheduledHandler
    {
        public override void ConfigureServices(IServiceCollection services, IConfiguration configuration) =>
            services.AddSingleton(seen);

        protected override Task RunAsync(IServiceProvider services, CancellationToken cancellationToken)
        {
            services.GetRequiredService<Seen>().AcceptsStaleReads.Add(
                services.GetRequiredService<IRequestContext>().AcceptsStaleReads);
            return Task.CompletedTask;
        }
    }

    public sealed record Job(string Name);

    private sealed class JobHandler(Seen seen) : QueueHandler<Job>
    {
        public override void ConfigureServices(IServiceCollection services, IConfiguration configuration) =>
            services.AddSingleton(seen);

        protected override Task ProcessAsync(IServiceProvider services, Job message, CancellationToken cancellationToken)
        {
            services.GetRequiredService<Seen>().AcceptsStaleReads.Add(
                services.GetRequiredService<IRequestContext>().AcceptsStaleReads);
            return Task.CompletedTask;
        }
    }

    private static async Task<bool> AcceptsStaleReadsAsync(
        string method, string path, Dictionary<string, string>? headers = null)
    {
        var response = await new NotesHandler().Handle(
            RoutedHandlerTests.Event(method, path, headers: headers), new TestLambdaContext());

        Assert.Equal(200, response.StatusCode);
        return JsonDocument.Parse(response.Body).RootElement.GetProperty("acceptsStaleReads").GetBoolean();
    }

    [Fact]
    public async Task Get_AcceptsStaleReads_BeforeAnythingIsResolvedForIt()
    {
        Assert.True(await AcceptsStaleReadsAsync("GET", "/notes"));
    }

    [Theory]
    [InlineData("POST", "/notes")]
    [InlineData("PUT", "/notes/1")]
    [InlineData("PATCH", "/notes/1")]
    [InlineData("DELETE", "/notes/1")]
    public async Task AnyOtherMethod_DoesNot(string method, string path)
    {
        Assert.False(await AcceptsStaleReadsAsync(method, path));
    }

    [Fact]
    public async Task GetThatWrites_DoesNot()
    {
        Assert.False(await AcceptsStaleReadsAsync("GET", "/notes/confirm"));
        Assert.Contains("GET /notes/confirm", new NotesHandler().RouteKeys);
    }

    [Theory]
    [InlineData("Bloop-Fresh-Read")]
    [InlineData("bloop-fresh-read")]
    public async Task Get_ThatAsksForFreshData_DoesNot(string headerName)
    {
        Assert.False(await AcceptsStaleReadsAsync("GET", "/notes", new() { [headerName] = "1" }));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("")]
    [InlineData("true")]
    public async Task Get_WithAnyOtherValueInTheHeader_StillAcceptsStaleReads(string value)
    {
        Assert.True(await AcceptsStaleReadsAsync("GET", "/notes", new() { [FreshRead.Header] = value }));
    }

    [Fact]
    public async Task TheHeader_DoesNotMakeAWriteAcceptStaleReads()
    {
        Assert.False(await AcceptsStaleReadsAsync("POST", "/notes", new() { [FreshRead.Header] = "0" }));
    }

    [Fact]
    public async Task ScheduledWork_DoesNotAcceptStaleReads()
    {
        var seen = new Seen();

        await new NightlyHandler(seen).Handle(new ScheduledEvent(), new TestLambdaContext());

        Assert.Equal([false], seen.AcceptsStaleReads);
    }

    [Fact]
    public async Task QueuedWork_DoesNotAcceptStaleReads()
    {
        var seen = new Seen();
        var batch = new SQSEvent
        {
            Records = [new SQSEvent.SQSMessage { MessageId = "1", Body = """{"name":"one"}""" }],
        };

        var response = await new JobHandler(seen).Handle(batch, new TestLambdaContext());

        Assert.Empty(response.BatchItemFailures);
        Assert.Equal([false], seen.AcceptsStaleReads);
    }
}
