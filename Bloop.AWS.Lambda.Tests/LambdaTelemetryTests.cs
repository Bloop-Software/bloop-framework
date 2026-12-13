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
            _flushed.Add((exporter.Name, timeout));
            Thread.Sleep(eachTakes);
            return exporter.Finishes;
        }))]);

        return telemetry;
    }

    [Fact]
    public void Flush_EverythingFinishes_FlushesEachEveryTime()
    {
        var telemetry = Telemetry(Plenty, ("traces", true), ("metrics", true), ("logs", true));

        telemetry.Flush(Plenty);
        telemetry.Flush(Plenty);

        Assert.Equal(["traces", "metrics", "logs", "traces", "metrics", "logs"], _flushed.Select(f => f.Name));
        Assert.All(_flushed, f => Assert.InRange(f.Timeout, 1, 2000));
    }

    [Fact]
    public void Flush_EachIsGivenOnlyWhatTheOnesBeforeItLeftOfTheBudget()
    {
        var telemetry = Telemetry(Plenty, eachTakes: TimeSpan.FromMilliseconds(150), ("traces", true), ("metrics", true), ("logs", true));

        telemetry.Flush(Plenty);

        Assert.Equal(["traces", "metrics", "logs"], _flushed.Select(f => f.Name));
        Assert.InRange(_flushed[1].Timeout, 1, 1850);
        Assert.InRange(_flushed[2].Timeout, 1, 1700);
    }

    [Fact]
    public void Flush_BudgetUsedUpByExportersThatFinished_LeavesTheRest_WithoutPausing()
    {
        var telemetry = Telemetry(Plenty, eachTakes: TimeSpan.FromMilliseconds(120), ("traces", true), ("metrics", true));

        telemetry.Flush(TimeSpan.FromMilliseconds(100));
        telemetry.Flush(TimeSpan.FromMilliseconds(100));

        Assert.Equal(["traces", "traces"], _flushed.Select(f => f.Name));
    }

    [Fact]
    public void Flush_LittleTimeLeftInTheInvocation_IsAllTheFlushMayTake()
    {
        var telemetry = Telemetry(Plenty, ("traces", true));

        telemetry.Flush(TimeSpan.FromMilliseconds(300));

        Assert.InRange(_flushed.Single().Timeout, 1, 300);
    }

    [Fact]
    public void Flush_NoTimeLeftInOneInvocation_DoesNotStartOne_AndDoesNotHoldBackTheNext()
    {
        var telemetry = Telemetry(Plenty, ("traces", true));

        telemetry.Flush(TimeSpan.FromMilliseconds(-50));
        Assert.Empty(_flushed);

        telemetry.Flush(Plenty);
        Assert.Single(_flushed);
    }

    [Fact]
    public void Flush_OneDoesNotFinishInTime_TheRestAreLeft_AndLaterRequestsDoNotWaitForItAgain()
    {
        var telemetry = Telemetry(Plenty, ("traces", false), ("metrics", true));

        telemetry.Flush(Plenty);
        telemetry.Flush(Plenty);
        telemetry.Flush(Plenty);

        Assert.Equal(["traces"], _flushed.Select(f => f.Name));
    }

    [Fact]
    public void Flush_OnceThePauseIsOver_IsTriedAgain()
    {
        var telemetry = Telemetry(TimeSpan.Zero, ("traces", false));

        telemetry.Flush(Plenty);
        telemetry.Flush(Plenty);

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
