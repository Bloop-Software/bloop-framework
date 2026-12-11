using Amazon.Runtime;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Bloop.AWS.AppSync;

// Signs a request to an AWS service that the SDK has no client for, with Signature
// Version 4. The address must carry no query string, as signing one is not supported.
public sealed class AwsRequestSigner(string service, string region)
{
    private const string Algorithm = "AWS4-HMAC-SHA256";

    public void Sign(HttpRequestMessage request, ReadOnlySpan<byte> body, ImmutableCredentials credentials, DateTimeOffset now)
    {
        var address = request.RequestUri ?? throw new ArgumentException("The request has no address", nameof(request));
        if (address.Query.Length > 0)
            throw new ArgumentException("A request with a query string cannot be signed", nameof(request));

        var time = now.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var date = time[..8];
        var scope = $"{date}/{region}/{service}/aws4_request";

        var headers = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["host"] = address.Authority,
            ["x-amz-date"] = time,
        };
        if (!string.IsNullOrEmpty(credentials.Token))
            headers["x-amz-security-token"] = credentials.Token;

        var signedHeaders = string.Join(';', headers.Keys);
        var canonical = string.Join('\n',
            request.Method.Method,
            address.AbsolutePath,
            "",
            string.Concat(headers.Select(header => $"{header.Key}:{header.Value}\n")),
            signedHeaders,
            Hex(SHA256.HashData(body)));
        var toSign = string.Join('\n', Algorithm, time, scope, Hex(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))));

        var key = Encoding.UTF8.GetBytes("AWS4" + credentials.SecretKey);
        foreach (var part in (string[])[date, region, service, "aws4_request", toSign])
            key = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(part));

        foreach (var (name, value) in headers.Where(header => header.Key != "host"))
            request.Headers.TryAddWithoutValidation(name, value);

        request.Headers.TryAddWithoutValidation(
            "Authorization",
            $"{Algorithm} Credential={credentials.AccessKey}/{scope}, SignedHeaders={signedHeaders}, Signature={Hex(key)}");
    }

    private static string Hex(byte[] bytes) => Convert.ToHexStringLower(bytes);
}
