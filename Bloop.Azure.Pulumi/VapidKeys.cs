using System.Buffers.Text;
using System.Security.Cryptography;

namespace Bloop.Azure.Deploy;

// The key pair a server is known by to the push services of browsers (VAPID, RFC 8292),
// in the form Web Push writes keys in: the public key as its point on the P-256 curve,
// uncompressed, and the private key as its number alone, each in base64url without padding.
public static class VapidKeys
{
    private const int CoordinateLength = 32;
    private const byte Uncompressed = 4;

    public static string PublicKey(string publicKeyPem)
    {
        var point = Read(publicKeyPem, includePrivate: false).Q;
        return Base64Url.EncodeToString([Uncompressed, .. point.X!, .. point.Y!]);
    }

    public static string PrivateKey(string privateKeyPem)
    {
        var parameters = Read(privateKeyPem, includePrivate: true);
        try
        {
            return Base64Url.EncodeToString(parameters.D);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(parameters.D);
        }
    }

    private static ECParameters Read(string pem, bool includePrivate)
    {
        using var key = ECDsa.Create();
        key.ImportFromPem(pem);

        var parameters = key.ExportParameters(includePrivate);
        if (key.KeySize != CoordinateLength * 8 || parameters.Q.X?.Length != CoordinateLength || parameters.Q.Y?.Length != CoordinateLength)
            throw new ArgumentException("A Web Push key is an ECDSA key on the P-256 curve", nameof(pem));

        return parameters;
    }
}
