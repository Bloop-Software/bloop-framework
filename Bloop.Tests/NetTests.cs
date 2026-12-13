using Bloop.Extensions;
using Bloop.Net;
using System.Diagnostics.Metrics;
using System.Net;
using Xunit;

namespace Bloop.Tests;

public class PublicAddressGuardTests
{
    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("52.94.236.248")]
    [InlineData("2606:4700:4700::1111")]
    [InlineData("2a00:1450:4009:80b::200e")]
    public void IsPublic_InternetAddresses_AreAllowed(string address) =>
        Assert.True(PublicAddressGuard.IsPublic(IPAddress.Parse(address)));

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("10.1.2.3")]
    [InlineData("100.64.0.1")]
    [InlineData("100.101.102.103")]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.1.10")]
    [InlineData("198.18.0.1")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::")]
    [InlineData("::1")]
    [InlineData("::ffff:10.0.0.1")]
    [InlineData("::ffff:169.254.169.254")]
    [InlineData("64:ff9b::a00:1")]
    [InlineData("fc00::1")]
    [InlineData("fd7a:115c:a1e0::1")]
    [InlineData("fe80::1")]
    [InlineData("fec0::1")]
    [InlineData("ff02::1")]
    [InlineData("2001:db8::1")]
    [InlineData("2001::1")]
    [InlineData("2002:a00:1::1")]
    [InlineData("3fff::1")]
    public void IsPublic_PrivateReservedAndTunnelledAddresses_AreRefused(string address) =>
        Assert.False(PublicAddressGuard.IsPublic(IPAddress.Parse(address)));
}

public class PublicInternetHttpHandlerTests
{
    [Theory]
    [InlineData("http://127.0.0.1:1/")]
    [InlineData("http://localhost:1/")]
    [InlineData("http://[::1]:1/")]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    public async Task Request_ToANonPublicAddress_IsRefusedBeforeConnecting(string address)
    {
        using var http = new HttpClient(PublicInternetHttpHandler.Create(TimeSpan.FromSeconds(2)));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync(address, TestContext.Current.CancellationToken));

        Assert.Contains(PublicInternetHttpHandler.BlockedMessage, ex.ToString());
    }

    [Fact]
    public void Handler_NeverFollowsRedirectsOrProxies()
    {
        using var handler = PublicInternetHttpHandler.Create();

        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseProxy);
    }

    [Fact]
    public void Handler_KeepsNoCookies_SoOneCallersCannotReachAnother()
    {
        using var handler = PublicInternetHttpHandler.Create();

        Assert.False(handler.UseCookies);
    }

    // The two requests go to ports nothing else here asks for, so each is told apart by
    // the port its measurements are labelled with.
    [Fact]
    public async Task Request_IsMeasuredApartFromOtherClients_SoAnAddressAUserChoseLabelsNoSharedMetric()
    {
        var measured = new List<(string Meter, int Port)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, source) =>
        {
            if (instrument.Meter.Name is "System.Net.Http" or PublicInternetHttpHandler.MeterName)
                source.EnableMeasurementEvents(instrument);
        };
        void Record(Instrument instrument, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            foreach (var tag in tags)
            {
                if (tag is { Key: "server.port", Value: int port })
                {
                    lock (measured)
                        measured.Add((instrument.Meter.Name, port));
                }
            }
        }
        listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) => Record(instrument, tags));
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) => Record(instrument, tags));
        listener.Start();

        using var guarded = new HttpClient(PublicInternetHttpHandler.Create(TimeSpan.FromSeconds(2)));
        using var plain = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        await Assert.ThrowsAsync<HttpRequestException>(
            () => guarded.GetAsync("http://127.0.0.1:2/", TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<HttpRequestException>(
            () => plain.GetAsync("http://127.0.0.1:3/", TestContext.Current.CancellationToken));

        lock (measured)
        {
            Assert.Contains(("System.Net.Http", 3), measured);
            Assert.Contains((PublicInternetHttpHandler.MeterName, 2), measured);
            Assert.DoesNotContain(("System.Net.Http", 2), measured);
        }
    }
}

public class SensitiveRequestTests
{
    [Fact]
    public void Request_IsOnlySensitiveOnceMarked()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://feeds.example/private-token.ics");
        Assert.False(request.HasSensitiveAddress());

        request.MarkAddressSensitive();

        Assert.True(request.HasSensitiveAddress());
    }
}

public class DateTimeExtensionsTests
{
    [Fact]
    public void ToUnixTimestampWithMilliseconds_UtcAndLocalAgree()
    {
        var utc = new DateTime(2026, 11, 16, 8, 30, 0, 250, DateTimeKind.Utc);

        Assert.Equal(1794817800250, utc.ToUnixTimestampWithMilliseconds());
        Assert.Equal(1794817800250, utc.ToLocalTime().ToUnixTimestampWithMilliseconds());
    }

    [Fact]
    public void ToUnixTimestampWithMilliseconds_UnspecifiedKind_IsRefused()
    {
        var unspecified = new DateTime(2026, 11, 16, 8, 30, 0, DateTimeKind.Unspecified);

        Assert.Throws<ArgumentException>(() => unspecified.ToUnixTimestampWithMilliseconds());
    }
}
