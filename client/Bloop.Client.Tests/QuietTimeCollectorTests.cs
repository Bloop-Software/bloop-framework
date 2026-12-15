using Xunit;

namespace Bloop.Client.Tests;

public class QuietTimeCollectorTests
{
    private readonly QuietTimeCollector _collector;
    private int _young;
    private int _collected;

    public QuietTimeCollectorTests() =>
        _collector = new QuietTimeCollector(TimeProvider.System, () => _young, () => _collected++);

    [Fact]
    public void AnAppThatHasDoneNothing_IsLeftAlone()
    {
        Tick(10);

        Assert.Equal(0, _collected);
    }

    [Fact]
    public void AnAppThatGoesQuiet_IsCollectedAFewTimes_AndThenLeftAlone()
    {
        _young += 3;
        Tick();
        Assert.Equal(0, _collected);

        Tick(10);
        Assert.Equal(QuietTimeCollector.Passes, _collected);

        _young++;
        Tick(10);
        Assert.Equal(QuietTimeCollector.Passes * 2, _collected);
    }

    [Fact]
    public void AnAppThatNeverGoesQuiet_IsCollectedNowAndThen()
    {
        for (var i = 0; i < QuietTimeCollector.BusyLimit * 3; i++)
        {
            _young++;
            Tick();
        }

        Assert.Equal(3, _collected);
    }

    [Fact]
    public void ACollectionThatCountsAsOneOfTheRuntimes_IsNotTakenForActivity()
    {
        var collector = new QuietTimeCollector(TimeProvider.System, () => _young, () => { _young++; _collected++; });
        _young++;
        for (var i = 0; i < 20; i++)
            collector.Tick();

        Assert.Equal(QuietTimeCollector.Passes, _collected);
    }

    private void Tick(int times = 1)
    {
        for (var i = 0; i < times; i++)
            _collector.Tick();
    }
}
