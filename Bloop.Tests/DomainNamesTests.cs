using Bloop.Net;
using Xunit;

namespace Bloop.Tests;

public class DomainNamesTests
{
    [Theory]
    [InlineData("acme.com", "acme.com")]
    [InlineData("  Acme.COM. ", "acme.com")]
    [InlineData("eng.acme.co.za", "eng.acme.co.za")]
    [InlineData("bücher.example", "xn--bcher-kva.example")]
    [InlineData("a-b.io", "a-b.io")]
    public void TryNormalize_AcceptsRegistrableNames_InTheirStoredForm(string input, string expected)
    {
        Assert.True(DomainNames.TryNormalize(input, out var domain));
        Assert.Equal(expected, domain);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("localhost")]
    [InlineData("192.168.1.10")]
    [InlineData("acme..com")]
    [InlineData("-acme.com")]
    [InlineData("acme-.com")]
    [InlineData("ac me.com")]
    [InlineData("acme.com/path")]
    [InlineData("user@acme.com")]
    [InlineData("_dmarc.acme.com")]
    public void TryNormalize_RefusesWhatIsNotADomainSomeoneCouldOwn(string? input)
    {
        Assert.False(DomainNames.TryNormalize(input, out _));
    }

    [Fact]
    public void TryNormalize_RefusesOverlongNamesAndLabels()
    {
        Assert.False(DomainNames.TryNormalize(new string('a', 64) + ".com", out _));
        Assert.False(DomainNames.TryNormalize(string.Join('.', Enumerable.Repeat(new string('a', 60), 5)), out _));
    }

    [Theory]
    [InlineData("ann@acme.com", true)]
    [InlineData("Ann@ACME.com", true)]
    [InlineData("ann@eng.acme.com", true)]
    [InlineData("ann@notacme.com", false)]
    [InlineData("ann@acme.com.evil.example", false)]
    [InlineData("ann@acme.co", false)]
    [InlineData("not-an-address", false)]
    [InlineData(null, false)]
    public void Covers_TheDomainAndItsSubdomains_Only(string? address, bool expected)
    {
        Assert.Equal(expected, DomainNames.Covers("acme.com", address));
    }

    [Theory]
    [InlineData("acme.com", true)]
    [InlineData("eng.acme.com", true)]
    [InlineData("notacme.com", false)]
    [InlineData(null, false)]
    public void IsWithin_TheDomainOrBeneathIt(string? candidate, bool expected)
    {
        Assert.Equal(expected, DomainNames.IsWithin(candidate, "acme.com"));
    }

    [Fact]
    public void DomainOf_GivesTheStoredFormOfTheAddresssDomain()
    {
        Assert.Equal("acme.com", DomainNames.DomainOf("Ann@Acme.Com"));
        Assert.Null(DomainNames.DomainOf("nobody"));
    }
}
