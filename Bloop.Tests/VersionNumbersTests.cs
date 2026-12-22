using Xunit;

namespace Bloop.Tests;

public class VersionNumbersTests
{
    [Theory]
    [InlineData("1.1.9", "1.2", true)]
    [InlineData("1.2", "1.2.0", false)]
    [InlineData("1.2.0", "1.2", false)]
    [InlineData("1.10", "1.9", false)]
    [InlineData("1.9", "1.10", true)]
    [InlineData("2", "10", true)]
    [InlineData("1.2.0.1", "1.2", false)]
    [InlineData("0.1.0", "0.1.0.1", true)]
    [InlineData("20261222101500-522116a", "1.2", false)]
    [InlineData("1.2", "1.3-beta", false)]
    [InlineData("1.2", null, false)]
    [InlineData(null, "1.2", false)]
    public void AVersion_IsBelowAnother_ByItsNumbers_NotItsText(string? version, string? other, bool below) =>
        Assert.Equal(below, VersionNumbers.IsBelow(version, other));

    [Theory]
    [InlineData("1", true)]
    [InlineData("1.2.3.4", true)]
    [InlineData("1.2.3.4.5", false)]
    [InlineData("1..2", false)]
    [InlineData("1.2 ", false)]
    [InlineData("v1.2", false)]
    [InlineData("1.1234567890", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void AVersion_IsOneToFourNumbers(string? version, bool isVersion) =>
        Assert.Equal(isVersion, VersionNumbers.IsVersion(version));
}
