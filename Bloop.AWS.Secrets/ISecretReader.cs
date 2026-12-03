namespace Bloop.AWS.Secrets;

public interface ISecretReader
{
    // Null when there is nothing to read: the secret does not exist or has no value yet.
    Task<string?> ReadAsync(string secretId, CancellationToken cancellationToken = default);
}
