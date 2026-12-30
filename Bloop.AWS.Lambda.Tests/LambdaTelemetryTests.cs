using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using System.Net;
using Xunit;

namespace Bloop.AWS.Lambda.Tests;

public class LambdaTelemetryTests
{
    private static readonly TimeSpan Plenty = TimeSpan.FromSeconds(30);

    private readonly List<(string Name, int Timeout)> _flushed = [];

    private LambdaTelemetry Telemetry(TimeSpan pause, params (string Name, bool Finishes)[] exporters) =>
        Telemetry(pause, TimeSpan.Zero, exporters);

    private LambdaTelemetry Telemetry(TimeSpan pause, TimeSpan eachTakes, params (string Name, bool Finishes)[] exporters)
    {
        var telemetry = new LambdaTelemetry(new ServiceCollection().BuildServiceProvider()) { PauseAfterTimeout = pause };

        telemetry.Start([.. exporters.Select(exporter => (Func<int, bool>)(timeout =>
        {
            lock (_flushed)
                _flushed.Add((exporter.Name, timeout));

            Thread.Sleep(eachTakes);
            return exporter.Finishes;
        }))]);

        return telemetry;
    }

    private IEnumerable<string> Flushed => _flushed.Select(f => f.Name).Order();

    [Fact]
    public async Task Flush_EverythingFinishes_FlushesEachEveryTime()
    {
        var telemetry = Telemetry(Plenty, ("traces", true), ("metrics", true), ("logs", true));

        await telemetry.FlushAsync(Plenty);
        await telemetry.FlushAsync(Plenty);

        Assert.Equal(["logs", "logs", "metrics", "metrics", "traces", "traces"], Flushed);
        Assert.All(_flushed, f => Assert.Equal(2000, f.Timeout));
    }

    [Fact]
    public async Task Flush_WaitsForTheSlowestExport_NotForOneAfterAnother()
    {
        var telemetry = Telemetry(Plenty, eachTakes: TimeSpan.FromMilliseconds(300), ("traces", true), ("metrics", true), ("logs", true));
        var started = System.Diagnostics.Stopwatch.GetTimestamp();

        await telemetry.FlushAsync(Plenty);

        Assert.Equal(["logs", "metrics", "traces"], Flushed);
        Assert.InRange(System.Diagnostics.Stopwatch.GetElapsedTime(started), TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(750));
    }

    [Fact]
    public async Task Flush_LittleTimeLeftInTheInvocation_IsAllEachExportMayTake()
    {
        var telemetry = Telemetry(Plenty, ("traces", true), ("metrics", true));

        await telemetry.FlushAsync(TimeSpan.FromMilliseconds(300));

        Assert.All(_flushed, f => Assert.InRange(f.Timeout, 1, 300));
        Assert.Equal(2, _flushed.Count);
    }

    [Fact]
    public async Task Flush_NoTimeLeftInOneInvocation_DoesNotStartOne_AndDoesNotHoldBackTheNext()
    {
        var telemetry = Telemetry(Plenty, ("traces", true));

        await telemetry.FlushAsync(TimeSpan.FromMilliseconds(-50));
        Assert.Empty(_flushed);

        await telemetry.FlushAsync(Plenty);
        Assert.Single(_flushed);
    }

    [Fact]
    public async Task Flush_OneDoesNotFinishInTime_LaterRequestsDoNotWaitForItAgain()
    {
        var telemetry = Telemetry(Plenty, ("traces", false), ("metrics", true));

        await telemetry.FlushAsync(Plenty);
        await telemetry.FlushAsync(Plenty);
        await telemetry.FlushAsync(Plenty);

        Assert.Equal(["metrics", "traces"], Flushed);
    }

    [Fact]
    public async Task Flush_OnceThePauseIsOver_IsTriedAgain()
    {
        var telemetry = Telemetry(TimeSpan.Zero, ("traces", false));

        await telemetry.FlushAsync(Plenty);
        await telemetry.FlushAsync(Plenty);

        Assert.Equal(2, _flushed.Count);
    }

    private static ILoggerFactory LoggingWith(string? databaseCommandLevel, string? otlpEndpoint = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [LambdaLogging.DatabaseCommandLevelSetting] = databaseCommandLevel,
                ["OTEL_EXPORTER_OTLP_ENDPOINT"] = otlpEndpoint,
            })
            .Build();

        return new ServiceCollection().AddLambdaTelemetry(configuration).BuildServiceProvider()
            .GetRequiredService<ILoggerFactory>();
    }

    [Fact]
    public void DatabaseCommands_AreLoggedFromWarning_WhileEverythingElseIsLoggedFromInformation()
    {
        using var logging = LoggingWith(null);

        var commands = logging.CreateLogger("Microsoft.EntityFrameworkCore.Database.Command");
        Assert.False(commands.IsEnabled(LogLevel.Information));
        Assert.True(commands.IsEnabled(LogLevel.Warning));
        Assert.True(logging.CreateLogger("Microsoft.EntityFrameworkCore.Update").IsEnabled(LogLevel.Information));
        Assert.True(logging.CreateLogger("Bloop.Core.Sites.SiteManager").IsEnabled(LogLevel.Information));
    }

    // Nothing is logged here, so nothing is sent to the endpoint.
    [Fact]
    public void DatabaseCommands_AreLoggedFromWarning_WhenLogsAreExportedToo()
    {
        using var logging = LoggingWith(null, otlpEndpoint: "http://localhost:4317");

        Assert.False(logging.CreateLogger("Microsoft.EntityFrameworkCore.Database.Command").IsEnabled(LogLevel.Information));
        Assert.True(logging.CreateLogger("Bloop.Core.Sites.SiteManager").IsEnabled(LogLevel.Information));
    }

    [Theory]
    [InlineData("Information")]
    [InlineData("information")]
    public void DatabaseCommands_AreLoggedFromTheLevelADeploymentAsksFor(string level)
    {
        using var logging = LoggingWith(level);

        Assert.True(logging.CreateLogger("Microsoft.EntityFrameworkCore.Database.Command").IsEnabled(LogLevel.Information));
    }

    [Theory]
    [InlineData("Chatty")]
    [InlineData("9")]
    public void ADatabaseCommandLevelThatIsNotOne_StopsTheFunctionStarting(string level)
    {
        var failure = Assert.Throws<InvalidOperationException>(() => LoggingWith(level));

        Assert.Contains(LambdaLogging.DatabaseCommandLevelSetting, failure.Message);
    }

    [Fact]
    public async Task NameLookups_AreMeasuredWithoutTheNameLookedUp()
    {
        var collected = new CollectedMetrics();
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddHttpClientMetrics()
            .AddReader(new BaseExportingMetricReader(collected))
            .Build();

        await Dns.GetHostAddressesAsync("localhost", TestContext.Current.CancellationToken);
        provider.ForceFlush();

        var lookups = collected.Points.Where(p => p.Metric == "dns.lookup.duration").ToList();
        Assert.NotEmpty(lookups);
        Assert.All(lookups, p => Assert.DoesNotContain("dns.question.name", p.TagKeys));
    }

    [Fact]
    public async Task Requests_KeepTheHostTheyWentTo_AsThoseToAddressesUsersChooseAreMeasuredElsewhere()
    {
        var collected = new CollectedMetrics();
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddHttpClientMetrics()
            .AddReader(new BaseExportingMetricReader(collected))
            .Build();

        using var plain = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        using var guarded = new HttpClient(Bloop.Net.PublicInternetHttpHandler.Create(TimeSpan.FromSeconds(2)));
        await Assert.ThrowsAsync<HttpRequestException>(
            () => plain.GetAsync("http://127.0.0.1:5/", TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<HttpRequestException>(
            () => guarded.GetAsync("http://127.0.0.1:4/", TestContext.Current.CancellationToken));
        provider.ForceFlush();

        var ports = collected.Points
            .Where(p => p.Metric == "http.client.request.duration")
            .Select(p => p.Tags.GetValueOrDefault("server.port"))
            .ToList();
        Assert.Contains(5, ports);
        Assert.DoesNotContain(4, ports);
    }

    private sealed class CollectedMetrics : BaseExporter<Metric>
    {
        private readonly List<(string Metric, Dictionary<string, object?> Tags)> _points = [];

        public IReadOnlyList<(string Metric, Dictionary<string, object?> Tags, IReadOnlyCollection<string> TagKeys)> Points
        {
            get
            {
                lock (_points)
                    return _points.Select(p => (p.Metric, p.Tags, (IReadOnlyCollection<string>)p.Tags.Keys)).ToList();
            }
        }

        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch)
            {
                foreach (ref readonly var point in metric.GetMetricPoints())
                {
                    var tags = new Dictionary<string, object?>();
                    foreach (var tag in point.Tags)
                        tags[tag.Key] = tag.Value;

                    lock (_points)
                        _points.Add((metric.Name, tags));
                }
            }

            return ExportResult.Success;
        }
    }
}
