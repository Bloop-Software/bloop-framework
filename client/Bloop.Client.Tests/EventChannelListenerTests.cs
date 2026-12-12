using Bloop.Client.Testing;
using Microsoft.Extensions.Time.Testing;
using System.Diagnostics;
using Xunit;

namespace Bloop.Client.Tests;

public class EventChannelListenerTests : IDisposable
{
    private static readonly EventChannel Channel = new("events.example.test", "sockets.example.test", "/people/a");

    private readonly FakeTimeProvider _clock = new();
    private readonly FakeEventServer _server = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly List<string> _received = [];
    private int _subscribed;

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
    }

    private Task Listen() => new EventChannelListener(_server, _clock).ListenAsync(
        Channel,
        "a-token",
        () => Interlocked.Increment(ref _subscribed),
        message =>
        {
            lock (_received)
                _received.Add(message);
        },
        _stop.Token);

    private static async Task Eventually(Func<bool> condition)
    {
        var waited = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(10), "It should have happened by now");
            await Task.Delay(5);
        }
    }

    private async Task<Task> ListeningAsync()
    {
        var listening = Listen();
        await Eventually(() => _subscribed == 1);
        return listening;
    }

    [Fact]
    public async Task Listening_SignsInAsTheServerExpects_AndHearsOnlyItsOwnChannel()
    {
        await ListeningAsync();

        _server.Publish("/people/b", "theirs");
        _server.Publish("/people/a", "mine");
        _server.Publish("/people/a", "mine again");
        await Eventually(() => _received.Count == 2);

        Assert.Equal(["mine", "mine again"], _received);
        Assert.Equal(["/people/a"], _server.Channels);
        Assert.Equal(
            (new Uri("wss://sockets.example.test/event/realtime"), "events.example.test", "a-token"),
            Assert.Single(_server.Attempts));
    }

    [Fact]
    public async Task OnlyEventsOfItsOwnSubscriptionAreHeard_AsTextOrInAList()
    {
        _server.SendsPlainText = true;
        await ListeningAsync();

        _server.Say(new { type = "data", id = "another subscription", @event = "not ours" });
        _server.Say(new { type = "something new" });
        _server.Publish("/people/a", "ours");
        await Eventually(() => _received.Count == 1);

        Assert.Equal(["ours"], _received);
    }

    [Fact]
    public async Task ARefusedChannel_EndsTheConnection()
    {
        _server.RefusesChannels = true;

        var refused = await Assert.ThrowsAsync<EventChannelException>(Listen);

        Assert.Contains("UnauthorizedException", refused.Message);
        Assert.Equal(0, _subscribed);
        Assert.Empty(_server.Channels);
    }

    [Fact]
    public async Task AServerThatCannotBeReached_IsReported()
    {
        _server.Unreachable = true;

        await Assert.ThrowsAsync<HttpRequestException>(Listen);
    }

    [Fact]
    public async Task AConnectionTheServerCloses_IsReported()
    {
        var listening = await ListeningAsync();

        _server.CloseAll();

        await Assert.ThrowsAsync<EventChannelException>(() => listening);
    }

    [Fact]
    public async Task AServerThatNeverAnswers_IsGivenUpOn()
    {
        _server.Silent = true;
        var listening = Listen();

        _clock.Advance(EventChannelListener.HandshakeTimeout);

        await Assert.ThrowsAsync<EventChannelException>(() => listening);
    }

    [Fact]
    public async Task KeepAlives_HoldTheConnectionOpen_AndSilenceEndsIt()
    {
        var listening = await ListeningAsync();

        for (var minute = 0; minute < 8; minute++)
        {
            _clock.Advance(TimeSpan.FromMinutes(1));
            _server.KeepAlive();
            await Task.Delay(30, TestContext.Current.CancellationToken);
        }

        Assert.False(listening.IsCompleted);

        _clock.Advance(EventChannelListener.DefaultSilence);

        await Assert.ThrowsAsync<EventChannelException>(() => listening);
    }

    [Fact]
    public async Task StoppingIt_IsACancellation()
    {
        var listening = await ListeningAsync();

        await _stop.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => listening);
        Assert.Empty(_server.Channels);
    }
}
