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
}
