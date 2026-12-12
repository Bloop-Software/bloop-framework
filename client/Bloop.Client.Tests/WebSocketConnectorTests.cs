using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Xunit;

namespace Bloop.Client.Tests;

// The real thing, against a server on this machine.
public sealed class WebSocketConnectorTests : IDisposable
{
    private readonly HttpListener _server = new();
    private readonly int _port;
    private readonly WebSocketConnector _connector = new();

    public WebSocketConnectorTests()
    {
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            _port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        _server.Prefixes.Add($"http://localhost:{_port}/");
        _server.Start();
    }

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private Uri Address => new($"ws://localhost:{_port}/event/realtime");

    public void Dispose() => _server.Close();

    private async Task<(WebSocket Socket, string? Offered)> AcceptAsync()
    {
        var context = await _server.GetContextAsync();
        var offered = context.Request.Headers["Sec-WebSocket-Protocol"];
        return ((await context.AcceptWebSocketAsync("aws-appsync-event-ws")).WebSocket, offered);
    }

    private static Task SayAsync(WebSocket socket, string text, bool ends = true) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, ends, Cancellation);

    [Fact]
    public async Task Messages_GoBothWays_WholeHoweverTheyAreSplit()
    {
        var accepting = AcceptAsync();
        await using var client = await _connector.ConnectAsync(
            Address, ["aws-appsync-event-ws", "header-eyJob3N0IjoiZXhhbXBsZSJ9"], Cancellation);
        var (server, offered) = await accepting;

        await client.SendAsync("""{"type":"connection_init"}""", Cancellation);
        var buffer = new byte[1024];
        var received = await server.ReceiveAsync(buffer, Cancellation);
        var large = new string('é', 5000);
        await SayAsync(server, "{\"type\":", ends: false);
        await SayAsync(server, "\"ka\"}");
        await SayAsync(server, large);

        Assert.Equal("aws-appsync-event-ws, header-eyJob3N0IjoiZXhhbXBsZSJ9", offered);
        Assert.Equal("""{"type":"connection_init"}""", Encoding.UTF8.GetString(buffer, 0, received.Count));
        Assert.Equal("""{"type":"ka"}""", await client.ReceiveAsync(Cancellation));
        Assert.Equal(large, await client.ReceiveAsync(Cancellation));
    }

    [Fact]
    public async Task ClosedByTheServer_ThereIsNothingMore()
    {
        var accepting = AcceptAsync();
        await using var client = await _connector.ConnectAsync(Address, ["aws-appsync-event-ws"], Cancellation);
        var (server, _) = await accepting;

        await server.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, Cancellation);

        Assert.Null(await client.ReceiveAsync(Cancellation));
    }

    [Fact]
    public async Task Waiting_CanBeCancelled()
    {
        var accepting = AcceptAsync();
        await using var client = await _connector.ConnectAsync(Address, ["aws-appsync-event-ws"], Cancellation);
        await accepting;
        using var stop = new CancellationTokenSource();

        var receiving = client.ReceiveAsync(stop.Token);
        stop.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => receiving);
    }

    [Fact]
    public async Task Refused_Throws()
    {
        var answering = Task.Run(async () =>
        {
            var context = await _server.GetContextAsync();
            context.Response.StatusCode = 401;
            context.Response.Close();
        }, Cancellation);

        await Assert.ThrowsAsync<WebSocketException>(
            () => _connector.ConnectAsync(Address, ["aws-appsync-event-ws"], Cancellation));
        await answering;
    }
}
