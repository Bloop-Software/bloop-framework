using Bloop.Security;
using System.Text;
using Xunit;

namespace Bloop.Tests;

public class TotpTests
{
    private static readonly byte[] RfcSecret = Encoding.ASCII.GetBytes("12345678901234567890");

    [Theory]
    [InlineData(59, "287082")]
    [InlineData(1111111109, "081804")]
    [InlineData(1234567890, "005924")]
    [InlineData(2000000000, "279037")]
    public void Compute_MatchesTheRfc6238Vectors(long unixSeconds, string expected) =>
        Assert.Equal(expected, Totp.Compute(RfcSecret, Totp.StepAt(DateTimeOffset.FromUnixTimeSeconds(unixSeconds))));

    [Fact]
    public void Match_AcceptsOneStepOfDriftEitherWay_AndNoMore()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
        var step = Totp.StepAt(now);

        Assert.Equal(step - 1, Totp.Match(RfcSecret, Totp.Compute(RfcSecret, step - 1), now));
        Assert.Equal(step + 1, Totp.Match(RfcSecret, Totp.Compute(RfcSecret, step + 1), now));
        Assert.Null(Totp.Match(RfcSecret, Totp.Compute(RfcSecret, step - 2), now));
        Assert.Null(Totp.Match(RfcSecret, Totp.Compute(RfcSecret, step + 2), now));
    }

    [Fact]
    public void Match_RefusesACodeFromAStepAlreadyUsed()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
        var code = Totp.Compute(RfcSecret, Totp.StepAt(now));

        Assert.Null(Totp.Match(RfcSecret, code, now, lastUsedStep: Totp.StepAt(now)));
    }

    [Theory]
    [InlineData(" 123 456 ", "123456")]
    [InlineData("123-456", "123456")]
    [InlineData("12345", null)]
    [InlineData("12345a", null)]
    [InlineData(null, null)]
    public void Normalize_KeepsSixDigitsOnly(string? code, string? expected) =>
        Assert.Equal(expected, Totp.Normalize(code));

    [Fact]
    public void BuildUri_EncodesTheSecretInBase32()
    {
        Assert.Equal("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", Totp.ToBase32(RfcSecret));
        Assert.Equal(
            "otpauth://totp/Synchrone:ann%40example.com?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ&issuer=Synchrone" +
            "&algorithm=SHA1&digits=6&period=30",
            Totp.BuildUri("Synchrone", "ann@example.com", RfcSecret));
    }
}
