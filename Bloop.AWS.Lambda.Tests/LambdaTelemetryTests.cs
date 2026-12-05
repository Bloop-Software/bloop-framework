using Microsoft.Extensions.DependencyInjection;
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

        telemetry.Flush(TimeSpan.FromMilliseconds(1000));

        Assert.Equal(["traces", "metrics", "logs"], _flushed.Select(f => f.Name));
        Assert.InRange(_flushed[1].Timeout, 1, 850);
        Assert.InRange(_flushed[2].Timeout, 1, 700);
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
}
