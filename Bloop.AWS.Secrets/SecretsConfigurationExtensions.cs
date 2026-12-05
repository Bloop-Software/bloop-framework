using Amazon.SecretsManager;
using Microsoft.Extensions.Configuration;

namespace Bloop.AWS.Secrets;

public static class SecretsConfigurationExtensions
{
    public const string Section = "Bloop:Secrets";

    extension(IConfigurationBuilder builder)
    {
        // Loads the secrets listed under Bloop:Secrets in the sources added so far, as
        // Bloop:Secrets:0:Id with Bloop:Secrets:0:Prefix and Bloop:Secrets:0:Optional
        // where needed. With none listed this adds nothing and never touches AWS.
        public IConfigurationBuilder AddSecretsManager(ISecretReader? reader = null)
        {
            var secrets = builder.Build().GetSection(Section).GetChildren()
                .Select(entry => new SecretReference(
                    entry["Id"] ?? "", entry["Prefix"], bool.TryParse(entry["Optional"], out var optional) && optional))
                .Where(secret => !string.IsNullOrWhiteSpace(secret.Id))
                .ToList();

            if (secrets.Count == 0)
                return builder;

            return builder.Add(new SecretsConfigurationSource(
                secrets, () => reader ?? new SecretsManagerReader(new AmazonSecretsManagerClient())));
        }
    }
}
