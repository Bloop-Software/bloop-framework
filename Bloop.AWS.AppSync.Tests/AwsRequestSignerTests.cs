using Amazon.Runtime;
using Xunit;

namespace Bloop.AWS.AppSync.Tests;

// Against AWS's published Signature Version 4 test suite.
public class AwsRequestSignerTests
{
    private static readonly DateTimeOffset SuiteTime = new(2015, 8, 30, 12, 36, 0, TimeSpan.Zero);
    private static readonly AwsRequestSigner Signer = new("service", "us-east-1");
    private static readonly ImmutableCredentials SuiteCredentials = new("AKIDEXAMPLE", "wJalrXUtnFEMI/K7MDENG+bPxRfiCYEXAMPLEKEY", null);

    private static string Header(HttpRequestMessage request, string name) =>
        Assert.Single(request.Headers.NonValidated[name]);

    [Theory]
    [InlineData("GET", "5fa00fa31553b73ebf1942676e86291e8372ff2a2260956d9b8aae1d763fbf31")]
    [InlineData("POST", "5da7c1a2acd57cee7505fc6676e4e544621c30862966e37dddb68e92efbe5d6b")]
    public void ARequest_IsSignedAsTheSuiteSigns(string method, string signature)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), "https://example.amazonaws.com/");

        Signer.Sign(request, [], SuiteCredentials, SuiteTime);

        Assert.Equal("20150830T123600Z", Header(request, "x-amz-date"));
        Assert.Equal(
            "AWS4-HMAC-SHA256 Credential=AKIDEXAMPLE/20150830/us-east-1/service/aws4_request, " +
            $"SignedHeaders=host;x-amz-date, Signature={signature}",
            Header(request, "Authorization"));
    }

    [Fact]
    public void ARolesCredentials_SendTheirTokenAndSignIt()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://example.amazonaws.com/");

        Signer.Sign(request, [], new ImmutableCredentials("AKIDEXAMPLE", "secret", "token"), SuiteTime);

        Assert.Equal("token", Header(request, "x-amz-security-token"));
        Assert.Contains("SignedHeaders=host;x-amz-date;x-amz-security-token,", Header(request, "Authorization"));
    }

    [Fact]
    public void AnAddressWithAQuery_IsRefused()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://example.amazonaws.com/?a=b");

        Assert.Throws<ArgumentException>(() => Signer.Sign(request, [], SuiteCredentials, SuiteTime));
    }
}
