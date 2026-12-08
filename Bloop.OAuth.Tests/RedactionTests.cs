using Xunit;

namespace Bloop.OAuth.Tests;

public class RedactionTests
{
    [Fact]
    public void Provider_PrintedForLogs_OmitsTheClientSecret()
    {
        var provider = OAuthProvider.Microsoft("client-ms", "very-secret-value");

        Assert.DoesNotContain("very-secret-value", provider.ToString());
        Assert.DoesNotContain("very-secret-value", $"{provider}");
        Assert.Contains("client-ms", provider.ToString());
    }

    [Fact]
    public void Tokens_PrintedForLogs_OmitEveryToken()
    {
        var text = new OAuthTokens("access-value", "refresh-value", "id-value", DateTimeOffset.UnixEpoch, "openid").ToString();

        Assert.DoesNotContain("access-value", text);
        Assert.DoesNotContain("refresh-value", text);
        Assert.DoesNotContain("id-value", text);
        Assert.Contains("openid", text);
    }

    [Fact]
    public void SecretMembers_AreMarkedSensitive_SoLogHostsMaskThemWhenDestructuring()
    {
        Assert.True(SensitiveMembers.IsSensitive(typeof(OAuthProvider).GetProperty(nameof(OAuthProvider.ClientSecret))!));
        Assert.All(
            new[] { nameof(OAuthTokens.AccessToken), nameof(OAuthTokens.RefreshToken), nameof(OAuthTokens.IdToken) },
            name => Assert.True(SensitiveMembers.IsSensitive(typeof(OAuthTokens).GetProperty(name)!)));
    }
}
