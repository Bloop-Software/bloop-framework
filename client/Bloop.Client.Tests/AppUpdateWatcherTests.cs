using Bloop.Client.Testing;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Bloop.Client.Tests;

public class AppUpdateWatcherTests
{
    private static readonly TimeSpan Day = TimeSpan.FromDays(1);
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 22, 9, 0, 0, TimeSpan.Zero));
    private readonly InMemoryDevicePreferences _preferences = new();
    private readonly FakeAppUpdateSource _store = new("store", Day, Day);
    private int _changes;

    private AppUpdateWatcher Watch(string running = "1.0", params IAppUpdateSource[] sources)
    {
        var watcher = new AppUpdateWatcher(
            sources.Length == 0 ? [_store] : sources, new AppBuild(AppPlatforms.Ios, running), _preferences, _clock);
        watcher.Changed += () => _changes++;
        return watcher;
    }

    [Fact]
    public async Task WithNothingNewer_NothingIsSaid()
    {
        var watcher = Watch();

        await watcher.StartAsync();

        Assert.Null(watcher.Update);
        Assert.Equal(1, _store.Checks);
        Assert.Equal(0, _changes);
    }

    [Fact]
    public async Task ANewerBuild_IsSaidOnce_AndAppliedByTheSourceThatFoundIt()
    {
        _store.Latest = new AppUpdate("1.1");
        var watcher = Watch();

        await watcher.StartAsync();
        await watcher.TickAsync();

        Assert.Equal(new AppUpdate("1.1"), watcher.Update);
        Assert.Equal(1, _changes);

        await watcher.ApplyAsync();
        Assert.Equal([new AppUpdate("1.1")], _store.Applied);
    }

    [Fact]
    public async Task ASource_IsAskedNoMoreOftenThanItSays_WhileOpenOrOnComingBack()
    {
        var page = new FakeAppUpdateSource("build", TimeSpan.FromMinutes(15), Minute);
        var watcher = Watch("a", page);
        await watcher.StartAsync();

        _clock.Advance(TimeSpan.FromSeconds(30));
        await watcher.ReturnedAsync();
        await watcher.TickAsync();
        Assert.Equal(1, page.Checks);

        _clock.Advance(Minute);
        await watcher.TickAsync();
        Assert.Equal(1, page.Checks);
        await watcher.ReturnedAsync();
        Assert.Equal(2, page.Checks);

        _clock.Advance(TimeSpan.FromMinutes(15));
        await watcher.TickAsync();
        Assert.Equal(3, page.Checks);
    }

    [Fact]
    public async Task AnotherStartWithinTheDay_AsksNothing_AndStillSaysWhatWasFound_AndWhereItIsGot()
    {
        _store.Latest = new AppUpdate("1.1", Address: new Uri("https://apps.example.test/app/id1"));
        await Watch().StartAsync();

        _clock.Advance(TimeSpan.FromHours(3));
        var again = Watch();
        await again.StartAsync();

        Assert.Equal(1, _store.Checks);
        Assert.Equal(new AppUpdate("1.1", Address: new Uri("https://apps.example.test/app/id1")), again.Update);

        _clock.Advance(Day);
        _store.Latest = null;
        await again.ReturnedAsync();
        Assert.Equal(2, _store.Checks);
        Assert.Null(again.Update);
    }

    [Fact]
    public async Task SomeoneHeldUpByARequiredUpdate_IsLetThroughAsSoonAsItIsLifted()
    {
        _store.Latest = new AppUpdate("1.1", Required: true);
        await Watch().StartAsync();

        _clock.Advance(TimeSpan.FromMinutes(5));
        var again = Watch();
        await again.StartAsync();
        Assert.Equal(2, _store.Checks);
        Assert.Equal(new AppUpdate("1.1", Required: true), again.Update);

        _store.Latest = null;
        await again.ReturnedAsync();
        Assert.Equal(3, _store.Checks);
        Assert.Null(again.Update);

        await again.ReturnedAsync();
        Assert.Equal(3, _store.Checks);
    }

    [Fact]
    public async Task OnceTheAppIsUpdated_WhatTheOldBuildFoundIsForgotten()
    {
        _store.Latest = new AppUpdate("1.1");
        await Watch().StartAsync();

        _store.Latest = null;
        var updated = Watch(running: "1.1");
        await updated.StartAsync();

        Assert.Equal(2, _store.Checks);
        Assert.Null(updated.Update);
    }

    [Fact]
    public async Task AnUpdateSetAside_StaysAside_UntilANewerOneIsFound()
    {
        _store.Latest = new AppUpdate("1.1");
        var watcher = Watch();
        await watcher.StartAsync();

        watcher.SetAside();
        Assert.Null(watcher.Update);

        _clock.Advance(Day);
        await watcher.TickAsync();
        Assert.Null(watcher.Update);

        var restarted = Watch();
        await restarted.StartAsync();
        Assert.Null(restarted.Update);

        _clock.Advance(Day);
        _store.Latest = new AppUpdate("1.2");
        await restarted.TickAsync();
        Assert.Equal(new AppUpdate("1.2"), restarted.Update);
    }

    [Fact]
    public async Task ARequiredUpdate_ComesFirst_AndCannotBeSetAside()
    {
        _store.Latest = new AppUpdate("1.2");
        var minimum = new FakeAppUpdateSource("minimum") { Latest = new AppUpdate("1.1", Required: true) };
        var watcher = Watch("1.0", _store, minimum);
        await watcher.StartAsync();

        Assert.Equal(new AppUpdate("1.1", Required: true), watcher.Update);

        watcher.SetAside();
        Assert.Equal(new AppUpdate("1.1", Required: true), watcher.Update);

        await watcher.ApplyAsync();
        Assert.Empty(_store.Applied);
        Assert.Single(minimum.Applied);
    }

    [Fact]
    public async Task ASourceThatCannotTell_LeavesWhatItFoundBefore_AndIsAskedAgainOnComingBack()
    {
        _store.Latest = new AppUpdate("1.1");
        var watcher = Watch();
        await watcher.StartAsync();

        _clock.Advance(Day);
        _store.Fails = true;
        await watcher.TickAsync();
        Assert.Equal(new AppUpdate("1.1"), watcher.Update);

        _store.Fails = false;
        _store.Latest = null;
        await watcher.ReturnedAsync();
        Assert.Null(watcher.Update);
        Assert.Equal(3, _store.Checks);
    }

    [Fact]
    public async Task ASourceThatRunsOutOfTime_IsPassedOver_AndTheOthersAreStillAsked()
    {
        var site = new FakeAppUpdateSource("site", Minute) { Latest = new AppUpdate("1.1") };
        _store.TimesOut = true;
        var watcher = Watch("1.0", _store, site);

        await watcher.StartAsync();

        Assert.Equal(new AppUpdate("1.1"), watcher.Update);
        Assert.Equal((1, 1), (_store.Checks, site.Checks));

        _store.TimesOut = false;
        _store.Latest = new AppUpdate("1.2");
        await watcher.ReturnedAsync();
        Assert.Equal(2, _store.Checks);
    }

    [Fact]
    public async Task ComingBackBeforeTheStart_AsksNothing()
    {
        var watcher = Watch();

        await watcher.ReturnedAsync();

        Assert.Equal(0, _store.Checks);
    }
}
