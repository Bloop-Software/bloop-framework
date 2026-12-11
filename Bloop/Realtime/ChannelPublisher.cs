namespace Bloop.Realtime;

// Says something to whoever is listening on a channel at that moment. Nothing is kept for
// anyone who is not, so what is said can only be word that there is something to look at.
public interface IChannelPublisher
{
    // Every channel is tried, even when another fails.
    Task PublishAsync(IReadOnlyCollection<string> channels, string message, CancellationToken cancellationToken = default);
}

public sealed class ChannelPublishException(string message, Exception? innerException = null) : Exception(message, innerException);
