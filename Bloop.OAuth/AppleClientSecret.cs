using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using System.Security.Cryptography;

namespace Bloop.OAuth;

// Apple issues no fixed client secret. Each one is a token the client signs itself, with
// the private key of a "Sign in with Apple" key from its developer account, and Apple
// accepts it for a few months at most. Making a fresh one per request means nothing
// expires while a deployment runs.
public static class AppleClientSecret
{
    public const string Audience = "https://appleid.apple.com";

    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    // The factory otherwise keeps signers by key id, and would go on using one whose key
    // has been disposed of.
    private static readonly CryptoProviderFactory Uncached = new() { CacheSignatureProviders = false };

    public static string Create(string teamId, string clientId, string keyId, string privateKey, DateTimeOffset now)
    {
        using var key = ReadKey(privateKey);

        return new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = teamId,
            Audience = Audience,
            Claims = new Dictionary<string, object> { ["sub"] = clientId },
            IssuedAt = now.UtcDateTime,
            Expires = now.Add(Lifetime).UtcDateTime,
            SigningCredentials = new SigningCredentials(
                new ECDsaSecurityKey(key) { KeyId = keyId }, SecurityAlgorithms.EcdsaSha256)
            {
                CryptoProviderFactory = Uncached,
            },
        });
    }

    public static bool IsKey(string? privateKey)
    {
        if (string.IsNullOrWhiteSpace(privateKey))
            return false;

        try
        {
            ReadKey(privateKey).Dispose();
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    // The .p8 file Apple hands out is PEM. A secret store that keeps one line per value
    // tends to lose the line breaks or keep them as the two characters "\n", so only the
    // key itself is read and the rest is ignored.
    private static ECDsa ReadKey(string privateKey)
    {
        var body = string.Concat(privateKey
            .Replace("\\n", "\n")
            .Split('\n', '\r')
            .Select(line => line.Trim())
            .Where(line => !line.StartsWith("-----", StringComparison.Ordinal))
            .SelectMany(line => line.Where(c => !char.IsWhiteSpace(c))));

        var key = ECDsa.Create();
        try
        {
            key.ImportPkcs8PrivateKey(Convert.FromBase64String(body), out _);
            return key;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            key.Dispose();
            throw new FormatException("The private key is not a PKCS#8 elliptic-curve key, which is what Apple's .p8 file holds");
        }
    }
}
