using System.Buffers.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Bloop.Client;

// EventsHost is the name the event API is signed in to by; SocketHost is where it is
// listened to.
public sealed record EventChannel(string EventsHost, string SocketHost, string Channel);

// The channel could not be listened to, or no longer can be.
public sealed class EventChannelException(string message) : Exception(message);

// Listens to a channel of an AppSync event API.
public sealed class EventChannelListener(ISocketConnector connector, TimeProvider timeProvider)
{
    public static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);

    // How long the server may say nothing, unless it names a time itself when connecting.
    // It sends a keep-alive every minute.
    public static readonly TimeSpan DefaultSilence = TimeSpan.FromMinutes(5);

    private const string Protocol = "aws-appsync-event-ws";

    // Returns only by throwing: OperationCanceledException once the caller cancels, and
    // something else when the connection is refused or lost, which the caller may make
    // again. Subscribed is called once the channel is being listened to; whatever was
    // said before that has been missed.
    public async Task ListenAsync(
        EventChannel channel, string token, Action subscribed, Action<string> received, CancellationToken cancellationToken)
    {
        using var silence = new CancellationTokenSource(HandshakeTimeout, timeProvider);
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, silence.Token);

        try
        {
            await ListenAsync(channel, token, subscribed, received, silence, ended.Token);
        }
        catch (Exception ex) when (ex is not EventChannelException && silence.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new EventChannelException("The server has gone quiet");
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
    }

    private async Task ListenAsync(
        EventChannel channel,
        string token,
        Action subscribed,
        Action<string> received,
        CancellationTokenSource silence,
        CancellationToken cancellationToken)
    {
        var subscription = Guid.NewGuid().ToString();
        var authorization = new ChannelAuthorization(token, channel.EventsHost);
        var allowedSilence = DefaultSilence;
        var isSubscribed = false;

        await using var socket = await connector.ConnectAsync(
            new Uri($"wss://{channel.SocketHost}/event/realtime"),
            [Protocol, "header-" + Base64Url.EncodeToString(
                JsonSerializer.SerializeToUtf8Bytes(authorization, EventChannelJson.Default.ChannelAuthorization))],
            cancellationToken);

        await SendAsync(socket, new ChannelRequest("connection_init"), cancellationToken);

        while (true)
        {
            var text = await socket.ReceiveAsync(cancellationToken)
                ?? throw new EventChannelException("The server closed the connection");
            var message = Read(text);

            switch (message.Type)
            {
                case "connection_ack":
                    if (message.ConnectionTimeoutMs is > 0 and var milliseconds)
                        allowedSilence = TimeSpan.FromMilliseconds(milliseconds);

                    await SendAsync(
                        socket, new ChannelRequest("subscribe", subscription, channel.Channel, authorization), cancellationToken);
                    break;

                case "subscribe_success" when message.Id == subscription:
                    isSubscribed = true;
                    subscribed();
                    break;

                case "data" when message.Id == subscription:
                    foreach (var occurrence in Events(message.Event))
                        received(occurrence);
                    break;

                case "connection_error" or "subscribe_error" or "error":
                    throw new EventChannelException($"The server refused: {text}");
            }

            if (isSubscribed)
                silence.CancelAfter(allowedSilence);
        }
    }

    private static Task SendAsync(ISocket socket, ChannelRequest request, CancellationToken cancellationToken) =>
        socket.SendAsync(JsonSerializer.Serialize(request, EventChannelJson.Default.ChannelRequest), cancellationToken);

    private static ChannelMessage Read(string text)
    {
        try
        {
            return JsonSerializer.Deserialize(text, EventChannelJson.Default.ChannelMessage) ?? new ChannelMessage();
        }
        catch (JsonException)
        {
            throw new EventChannelException("The server sent something that is not an event");
        }
    }

    private static IEnumerable<string> Events(JsonElement? sent) => sent switch
    {
        { ValueKind: JsonValueKind.String } one => [one.GetString()!],
        { ValueKind: JsonValueKind.Array } several =>
            several.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!),
        _ => [],
    };
}

internal sealed record ChannelAuthorization(
    [property: JsonPropertyName("Authorization")] string Token,
    [property: JsonPropertyName("host")] string Host);

internal sealed record ChannelRequest(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("id")] string? Id = null,
    [property: JsonPropertyName("channel")] string? Channel = null,
    [property: JsonPropertyName("authorization")] ChannelAuthorization? Authorization = null);

internal sealed record ChannelMessage(
    [property: JsonPropertyName("type")] string? Type = null,
    [property: JsonPropertyName("id")] string? Id = null,
    [property: JsonPropertyName("connectionTimeoutMs")] double? ConnectionTimeoutMs = null,
    [property: JsonPropertyName("event")] JsonElement? Event = null);

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ChannelAuthorization))]
[JsonSerializable(typeof(ChannelRequest))]
[JsonSerializable(typeof(ChannelMessage))]
internal sealed partial class EventChannelJson : JsonSerializerContext;
