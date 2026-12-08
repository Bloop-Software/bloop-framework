using System.Text.Json;

namespace Bloop.Queues;

// Hands messages to work that runs later, off the caller's path. A message that is taken
// is delivered at least once, so whatever processes it must cope with seeing it again.
public interface IMessageQueue<TMessage>
{
    Task SendAsync(IReadOnlyCollection<TMessage> messages, CancellationToken cancellationToken = default);
}

public sealed class MessageQueueException(string message, Exception? innerException = null) : Exception(message, innerException);

// How a message is written into a queue and read back out of it, the same for every
// kind of queue.
public static class QueueMessages
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string Write<TMessage>(TMessage message) => JsonSerializer.Serialize(message, Json);

    public static TMessage Read<TMessage>(string body) =>
        JsonSerializer.Deserialize<TMessage>(body, Json)
        ?? throw new JsonException($"The message is not a {typeof(TMessage).Name}");
}
