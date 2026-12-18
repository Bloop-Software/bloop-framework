using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using System.Security.Cryptography;
using System.Web;
using Xunit;

namespace Bloop.OAuth.Tests;

public class AppleClientSecretTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);

    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    private string Pem => _key.ExportPkcs8PrivateKeyPem();

    [Fact]
    public async Task Create_SignsWhatAppleAsksFor_WithTheKeyItWasGiven()
    {
        var secret = AppleClientSecret.Create("TEAM123456", "app.example.signin", "KEY1234567", Pem, Now);

        var result = await new JsonWebTokenHandler().ValidateTokenAsync(secret, new TokenValidationParameters
        {
            ValidIssuer = "TEAM123456",
            ValidAudience = "https://appleid.apple.com",
            IssuerSigningKey = new ECDsaSecurityKey(ECDsa.Create(_key.ExportParameters(includePrivateParameters: false))),
            ValidateLifetime = false,
        });

        Assert.True(result.IsValid, result.Exception?.Message);
        var token = (JsonWebToken)result.SecurityToken;
        Assert.Equal("ES256", token.Alg);
        Assert.Equal("KEY1234567", token.Kid);
        Assert.Equal("app.example.signin", token.Subject);
        Assert.Equal(Now.UtcDateTime, token.IssuedAt);
        Assert.Equal(Now.Add(AppleClientSecret.Lifetime).UtcDateTime, token.ValidTo);
    }

    [Fact]
    public void Create_CanBeCalledAgainWithTheSameKeyId()
    {
        var first = AppleClientSecret.Create("TEAM123456", "app.example.signin", "KEY1234567", Pem, Now);
        var second = AppleClientSecret.Create("TEAM123456", "app.example.signin", "KEY1234567", Pem, Now.AddMinutes(1));

        Assert.NotEqual(first, second);
    }

    [Fact]
    public void AKey_IsReadHoweverASecretStoreKeptItsLines()
    {
        var body = string.Concat(Pem.Split('\n').Where(line => !line.StartsWith("-----")).Select(line => line.Trim()));

        Assert.True(AppleClientSecret.IsKey(Pem));
        Assert.True(AppleClientSecret.IsKey(Pem.Replace("\n", "\\n")));
        Assert.True(AppleClientSecret.IsKey(Pem.Replace("\n", "\r\n")));
        Assert.True(AppleClientSecret.IsKey(Pem.Replace("\n", " ").Replace("-----BEGIN PRIVATE KEY-----", "").Replace("-----END PRIVATE KEY-----", "")));
        Assert.True(AppleClientSecret.IsKey(body));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a key")]
    [InlineData("AAAA")]
    public void WhatIsNotAKey_IsToldApart(string? value)
    {
        Assert.False(AppleClientSecret.IsKey(value));
        if (!string.IsNullOrWhiteSpace(value))
            Assert.Throws<FormatException>(() => AppleClientSecret.Create("TEAM123456", "client", "KEY1234567", value, Now));
    }

    [Fact]
    public void AnRsaKey_IsNotAppleKey()
    {
        using var rsa = RSA.Create(2048);

        Assert.False(AppleClientSecret.IsKey(rsa.ExportPkcs8PrivateKeyPem()));
    }

    [Fact]
    public void Apple_AsksForItsAnswerAsAPostedForm()
    {
        var url = OAuthClient.BuildAuthorizeUrl(
            OAuthProvider.Apple("app.example.signin", "secret"),
            new AuthorizeRequest("https://api.example.com/cb", ["name", "email"], "state-1"));

        var uri = new Uri(url);
        var query = HttpUtility.ParseQueryString(uri.Query);

        Assert.Equal("https://appleid.apple.com/auth/authorize", uri.GetLeftPart(UriPartial.Path));
        Assert.Equal("form_post", query["response_mode"]);
        Assert.Equal("name email", query["scope"]);
    }
}
