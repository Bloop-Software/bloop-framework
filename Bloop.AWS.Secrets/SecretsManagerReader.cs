using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;

namespace Bloop.AWS.Secrets;

public sealed class SecretsManagerReader(IAmazonSecretsManager client) : ISecretReader
{
    public async Task<string?> ReadAsync(string secretId, CancellationToken cancellationToken = default)
    {
        GetSecretValueResponse response;

        try
        {
            response = await client.GetSecretValueAsync(
                new GetSecretValueRequest { SecretId = secretId }, cancellationToken);
        }
        catch (ResourceNotFoundException)
        {
            return null;
        }

        return response.SecretString
            ?? throw new InvalidOperationException($"Secret '{secretId}' holds binary data, which is not supported");
    }
}
