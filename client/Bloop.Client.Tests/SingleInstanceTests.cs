using Bloop.Client.Desktop;
using System.IO.Pipes;
using Xunit;

namespace Bloop.Client.Tests;

public class SingleInstanceTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    private static string UniqueName() => $"bloop-tests-{Guid.NewGuid():N}";

    private static (Func<IReadOnlyList<string>, Task> Listener, Task<List<IReadOnlyList<string>>> Received) Expect(int count)
    {
        var received = new List<IReadOnlyList<string>>();
        var done = new TaskCompletionSource<List<IReadOnlyList<string>>>(TaskCreationOptions.RunContinuationsAsynchronously);

        return (arguments =>
        {
            lock (received)
            {
                received.Add(arguments);
                if (received.Count == count)
                    done.TrySetResult(received);
            }

            return Task.CompletedTask;
        }, done.Task);
    }

    // On a thread of its own that lives until the test is finished, as a launch's Main
    // does, since the thread that takes the running copy's place holds it.
    private static Task<(SingleInstance Instance, string Argument, bool Runs)> LaunchAsync(
        string name, string argument, ManualResetEventSlim finished)
    {
        var launched = new TaskCompletionSource<(SingleInstance, string, bool)>(TaskCreationOptions.RunContinuationsAsynchronously);
        new Thread(() =>
        {
            try
            {
                using var instance = SingleInstance.Claim(name);
                launched.SetResult((instance, argument, instance.ShouldRun([argument], TimeSpan.FromSeconds(15))));
                finished.Wait();
            }
            catch (Exception ex)
            {
                launched.TrySetException(ex);
            }
        }) { IsBackground = true }.Start();
        return launched.Task;
    }

    [Fact]
    public async Task ALaterLaunch_HandsItsArgumentsToTheRunningCopy()
    {
        var name = UniqueName();
        using var running = SingleInstance.Claim(name);
        var (listener, received) = Expect(1);
        running.Listen(listener);

        using var later = SingleInstance.Claim(name);

        Assert.True(running.IsFirst);
        Assert.False(later.IsFirst);
        Assert.True(await later.ForwardAsync(["--open", "https://my.synchrone.app/invite/abc-é"], Patience));
        Assert.Equal(["--open", "https://my.synchrone.app/invite/abc-é"], Assert.Single(await received.WaitAsync(Patience)));
    }

    [Fact]
    public async Task ArgumentsThatArriveBeforeAnyoneListens_AreKeptForTheListener_InOrder()
    {
        var name = UniqueName();
        using var running = SingleInstance.Claim(name);

        using (var first = SingleInstance.Claim(name))
            Assert.True(await first.ForwardAsync(["first"], Patience));
        using (var second = SingleInstance.Claim(name))
            Assert.True(await second.ForwardAsync([], Patience));

        var (listener, received) = Expect(2);
        running.Listen(listener);

        Assert.Equal([["first"], []], await received.WaitAsync(Patience));
    }

    [Fact]
    public async Task AMalformedMessage_IsIgnored_AndTheNextLaunchStillGetsThrough()
    {
        var name = UniqueName();
        using var running = SingleInstance.Claim(name);
        var (listener, received) = Expect(1);
        running.Listen(listener);

        await using (var pipe = new NamedPipeClientStream(".", SingleInstance.PipeNameFor(name), PipeDirection.Out))
        {
            await pipe.ConnectAsync(TestContext.Current.CancellationToken);
            await pipe.WriteAsync(BitConverter.GetBytes(int.MaxValue), TestContext.Current.CancellationToken);
        }

        using var later = SingleInstance.Claim(name);
        Assert.True(await later.ForwardAsync(["real"], Patience));

        Assert.Equal(["real"], Assert.Single(await received.WaitAsync(Patience)));
    }

    [Fact]
    public async Task APipeLeftBehindByACrashedCopy_DoesNotStopTheNextOneListening()
    {
        if (OperatingSystem.IsWindows())
            return;

        var name = UniqueName();
        var leftBehind = Path.Combine(Path.GetTempPath(), "CoreFxPipe_" + SingleInstance.PipeNameFor(name));
        await File.WriteAllTextAsync(leftBehind, "", TestContext.Current.CancellationToken);

        using var running = SingleInstance.Claim(name);
        var (listener, received) = Expect(1);
        running.Listen(listener);
        using var later = SingleInstance.Claim(name);

        Assert.True(await later.ForwardAsync(["after a crash"], Patience));
        Assert.Equal(["after a crash"], Assert.Single(await received.WaitAsync(Patience)));
    }

    [Fact]
    public async Task WhenTheRunningCopyLetsGo_ALaterLaunchTakesItsPlace()
    {
        var name = UniqueName();
        using var claimed = new ManualResetEventSlim();
        using var closing = new ManualResetEventSlim();
        var owner = new Thread(() =>
        {
            using var running = SingleInstance.Claim(name);
            claimed.Set();
            closing.Wait();
        });
        owner.Start();
        claimed.Wait(Patience);

        using var later = SingleInstance.Claim(name);
        Assert.False(later.IsFirst);
        Assert.False(later.TakeOver(TimeSpan.FromMilliseconds(100)));

        closing.Set();
        Assert.True(later.TakeOver(Patience));
        Assert.True(later.IsFirst);
        owner.Join(Patience);

        var (listener, received) = Expect(1);
        later.Listen(listener);
        using var next = SingleInstance.Claim(name);
        Assert.False(next.IsFirst);
        Assert.True(await next.ForwardAsync(["after the hand-over"], Patience));
        Assert.Equal(["after the hand-over"], Assert.Single(await received.WaitAsync(Patience)));
    }

    [Fact]
    public async Task ALaterLaunch_ShouldNotRun_OnceTheRunningCopyHasItsArguments()
    {
        var name = UniqueName();
        using var running = SingleInstance.Claim(name);
        var (listener, received) = Expect(1);
        running.Listen(listener);

        using var later = SingleInstance.Claim(name);

        Assert.True(running.ShouldRun(["first"], Patience));
        Assert.False(later.ShouldRun(["later"], Patience));
        Assert.Equal(["later"], Assert.Single(await received.WaitAsync(Patience)));
    }

    [Fact]
    public async Task TheRunningCopyAnswers_OnlyOnceTheAppHasActed()
    {
        var name = UniqueName();
        using var running = SingleInstance.Claim(name);
        var acted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        running.Listen(_ => acted.Task);
        using var later = SingleInstance.Claim(name);

        var forwarding = later.ForwardAsync(["link"], Patience);
        await Task.Delay(TimeSpan.FromMilliseconds(300), TestContext.Current.CancellationToken);
        Assert.False(forwarding.IsCompleted);

        acted.SetResult();
        Assert.True(await forwarding.WaitAsync(Patience, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AnAppThatFailsToAct_IsNotAHandOver()
    {
        var name = UniqueName();
        using var running = SingleInstance.Claim(name);
        running.Listen(_ => Task.FromException(new InvalidOperationException("The window has gone")));
        using var later = SingleInstance.Claim(name);

        Assert.False(await later.ForwardAsync(["link"], Patience));
    }

    [Fact]
    public async Task OnceTheRunningCopyStopsAccepting_ALaterLaunchIsNotToldItsArgumentsWereTaken()
    {
        var name = UniqueName();
        using var running = SingleInstance.Claim(name);
        var (listener, received) = Expect(1);
        running.Listen(listener);
        running.StopAccepting();

        using var later = SingleInstance.Claim(name);

        Assert.False(await later.ForwardAsync(["too late"], TimeSpan.FromMilliseconds(500)));
        Assert.False(received.IsCompleted);
    }

    // As a closing copy's pipe can, on Unix especially, where a launch's connection is
    // queued before anyone accepts it.
    [Fact]
    public async Task APipeThatTakesTheArgumentsButNeverAnswers_IsNotAHandOver()
    {
        var name = UniqueName();
        using var held = new Mutex(
            initiallyOwned: true, name, new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false }, out _);
        await using var silent = new NamedPipeServerStream(
            SingleInstance.PipeNameFor(name), PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        var connected = silent.WaitForConnectionAsync(TestContext.Current.CancellationToken);

        using var later = SingleInstance.Claim(name);

        Assert.False(await later.ForwardAsync(["unanswered"], TimeSpan.FromMilliseconds(500)));
        await connected.WaitAsync(Patience, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task TwoLaunchesWhileTheRunningCopyCloses_OneTakesItsPlace_AndTheOtherHandsItItsArguments()
    {
        var name = UniqueName();
        using var claimed = new ManualResetEventSlim();
        using var closing = new ManualResetEventSlim();
        var owner = new Thread(() =>
        {
            using var running = SingleInstance.Claim(name);
            running.StopAccepting();
            claimed.Set();
            closing.Wait();
        });
        owner.Start();
        claimed.Wait(Patience);

        var finished = new ManualResetEventSlim();
        var first = LaunchAsync(name, "first", finished);
        var second = LaunchAsync(name, "second", finished);
        await Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);
        closing.Set();

        try
        {
            var launches = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
            var winner = Assert.Single(launches, l => l.Runs);
            var loser = Assert.Single(launches, l => !l.Runs);
            Assert.True(winner.Instance.IsFirst);
            var (listener, received) = Expect(1);
            winner.Instance.Listen(listener);
            Assert.Equal([loser.Argument], Assert.Single(await received.WaitAsync(Patience)));
        }
        finally
        {
            finished.Set();
            owner.Join(Patience);
        }
    }

    [Fact]
    public async Task OnceTheRunningCopyHasGone_ForwardingGivesUp()
    {
        var name = UniqueName();
        var running = SingleInstance.Claim(name);
        using var later = SingleInstance.Claim(name);
        running.Dispose();

        Assert.False(await later.ForwardAsync(["lost"], TimeSpan.FromMilliseconds(300)));
    }
}
