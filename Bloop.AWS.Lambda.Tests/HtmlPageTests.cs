using Bloop.AWS.Lambda.Routing;
using System.Net;
using Xunit;

namespace Bloop.AWS.Lambda.Tests;

public class HtmlPageTests
{
    [Fact]
    public void APage_RunsNoScript_IsNeverCached_AndSaysNothingOfWhereItsVisitorCameFrom()
    {
        var page = HtmlPage.Render(HttpStatusCode.OK, "en", "A <title>", "p { margin: 0; }", "<p>Hello</p>");

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("text/html; charset=utf-8", page.ContentType);
        Assert.Equal("no-store", page.Headers["Cache-Control"]);
        Assert.Equal("no-referrer", page.Headers["Referrer-Policy"]);
        Assert.Equal("nosniff", page.Headers["X-Content-Type-Options"]);
        Assert.Equal("DENY", page.Headers["X-Frame-Options"]);
        Assert.Equal(
            "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'",
            page.Headers["Content-Security-Policy"]);
        Assert.StartsWith("<!DOCTYPE html>\n<html lang=\"en\">", page.Body!.ReplaceLineEndings("\n"));
        Assert.Contains("<title>A &lt;title&gt;</title>", page.Body);
        Assert.Contains("<p>Hello</p>", page.Body);
        Assert.DoesNotContain("<script", page.Body);
    }

    [Theory]
    [InlineData("<b onclick=\"x()\">", "&lt;b onclick=&quot;x()&quot;&gt;")]
    [InlineData("Tom & Jerry's", "Tom &amp; Jerry&#x27;s")]
    [InlineData(null, "")]
    public void WhatAPersonWrote_IsEncoded(string? written, string expected) => Assert.Equal(expected, HtmlPage.Encode(written));
}
