using System.Buffers.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Bloop.Client.Testing;

// An AppSync event API that holds its connections in memory.
public sealed class FakeEventServer : ISocketConnector
{
    private readonly Lock _lock = new();
    private readonly List<Connection> _open = [];
    private readonly List<(Uri Address, string Host, string Token)> _attempts = [];

    // The network is down, or lets no WebSocket through.
    public bool Unreachable { get; set; }

    // The authorizer says no to the channel.
    public bool RefusesChannels { get; set; }

    // The server accepts a connection and then says nothing.
    public bool Silent { get; set; }

    // Sends an event as the text it is, rather than in a list.
    public bool SendsPlainText { get; set; }

    public IReadOnlyList<(Uri Address, string Host, string Token)> Attempts
    {
        get
        {
            lock (_lock)
                return [.. _attempts];
        }
    }

    // The channels being listened to.
    public IReadOnlyList<string> Channels
    {
        get
        {
            lock (_lock)
                return [.. _open.Select(c => c.Channel).OfType<string>()];
        }
    }

    public void Publish(string channel, string message)
    {
        foreach (var connection in Open().Where(c => c.Channel == channel))
        {
            connection.Say(SendsPlainText
                ? new { type = "data", id = connection.Subscription, @event = message }
                : new { type = "data", id = connection.Subscription, @event = new[] { message } });
        }
    }

    public void KeepAlive()
    {
        foreach (var connection in Open())
            connection.Say(new { type = "ka" });
    }

    // Says something of a kind the test makes up.
    public void Say(object message)
    {
        foreach (var connection in Open())
            connection.Say(message);
    }

    public void CloseAll()
    {
        foreach (var connection in Open())
            connection.Close();
    }

    public Task<ISocket> ConnectAsync(Uri address, IReadOnlyList<string> subprotocols, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var header = subprotocols.Single(p => p.StartsWith("header-", StringComparison.Ordinal))["header-".Length..];
        var authorization = JsonDocument.Parse(Base64Url.DecodeFromChars(header)).RootElement;

        lock (_lock)
        {
            _attempts.Add((
                address, authorization.GetProperty("host").GetString()!, authorization.GetProperty("Authorization").GetString()!));

            if (Unreachable || !subprotocols.Contains("aws-appsync-event-ws"))
                return Task.FromException<ISocket>(new HttpRequestException("unreachable"));

            var connection = new Connection(this);
            _open.Add(connection);
            return Task.FromResult<ISocket>(connection);
        }
    }

    private List<Connection> Open()
    {
        lock (_lock)
            return [.. _open];
    }

    private sealed class Connection(FakeEventServer server) : ISocket
    {
        private readonly Channel<string> _said = System.Threading.Channels.Channel.CreateUnbounded<string>();

        public string? Subscription { get; private set; }

        public string? Channel { get; private set; }

        public void Say(object message) => _said.Writer.TryWrite(JsonSerializer.Serialize(message));

        public void Close()
        {
            lock (server._lock)
                server._open.Remove(this);
            _said.Writer.TryComplete();
        }

        public Task SendAsync(string message, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var request = JsonDocument.Parse(message).RootElement;

            switch (request.GetProperty("type").GetString())
            {
                case "connection_init" when !server.Silent:
                    Say(new { type = "connection_ack", connectionTimeoutMs = 300000 });
                    break;

                case "subscribe":
                    var id = request.GetProperty("id").GetString()!;
                    if (server.RefusesChannels)
                    {
                        Say(new { type = "subscribe_error", id, errors = new[] { new { errorType = "UnauthorizedException" } } });
                        break;
                    }

                    (Subscription, Channel) = (id, request.GetProperty("channel").GetString());
                    Say(new { type = "subscribe_success", id });
                    break;
            }

            return Task.CompletedTask;
        }

        public async Task<string?> ReceiveAsync(CancellationToken cancellationToken = default)
        {
            while (await _said.Reader.WaitToReadAsync(cancellationToken))
            {
                if (_said.Reader.TryRead(out var message))
                    return message;
            }

            return null;
        }

        public ValueTask DisposeAsync()
        {
            Close();
            return ValueTask.CompletedTask;
        }
    }
}
