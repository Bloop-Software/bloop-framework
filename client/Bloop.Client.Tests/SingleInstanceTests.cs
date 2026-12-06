using Bloop.Client.Desktop;
using System.IO.Pipes;
using Xunit;

namespace Bloop.Client.Tests;

public class SingleInstanceTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    private static string UniqueName() => $"bloop-tests-{Guid.NewGuid():N}";

    private static (Action<IReadOnlyList<string>> Listener, Task<List<IReadOnlyList<string>>> Received) Expect(int count)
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
        }, done.Task);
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
    public async Task OnceTheRunningCopyHasGone_ForwardingGivesUp()
    {
        var name = UniqueName();
        var running = SingleInstance.Claim(name);
        using var later = SingleInstance.Claim(name);
        running.Dispose();

        Assert.False(await later.ForwardAsync(["lost"], TimeSpan.FromMilliseconds(300)));
    }
}
