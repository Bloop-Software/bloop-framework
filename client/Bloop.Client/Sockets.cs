using System.Net.WebSockets;
using System.Text;

namespace Bloop.Client;

// A WebSocket connection that carries text.
public interface ISocket : IAsyncDisposable
{
    Task SendAsync(string message, CancellationToken cancellationToken = default);

    // Null once the other side has closed the connection.
    Task<string?> ReceiveAsync(CancellationToken cancellationToken = default);
}

public interface ISocketConnector
{
    Task<ISocket> ConnectAsync(Uri address, IReadOnlyList<string> subprotocols, CancellationToken cancellationToken = default);
}

public sealed class WebSocketConnector : ISocketConnector
{
    public async Task<ISocket> ConnectAsync(
        Uri address, IReadOnlyList<string> subprotocols, CancellationToken cancellationToken = default)
    {
        var socket = new ClientWebSocket();

        try
        {
            foreach (var subprotocol in subprotocols)
                socket.Options.AddSubProtocol(subprotocol);

            await socket.ConnectAsync(address, cancellationToken);
            return new Connection(socket);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private sealed class Connection(ClientWebSocket socket) : ISocket
    {
        private readonly byte[] _buffer = new byte[4096];

        public Task SendAsync(string message, CancellationToken cancellationToken = default) =>
            socket.SendAsync(Encoding.UTF8.GetBytes(message).AsMemory(), WebSocketMessageType.Text, endOfMessage: true, cancellationToken)
                .AsTask();

        public async Task<string?> ReceiveAsync(CancellationToken cancellationToken = default)
        {
            using var message = new MemoryStream();

            while (true)
            {
                var part = await socket.ReceiveAsync(_buffer.AsMemory(), cancellationToken);
                if (part.MessageType == WebSocketMessageType.Close)
                    return null;

                message.Write(_buffer, 0, part.Count);
                if (part.EndOfMessage)
                    return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            }
        }

        public ValueTask DisposeAsync()
        {
            socket.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
