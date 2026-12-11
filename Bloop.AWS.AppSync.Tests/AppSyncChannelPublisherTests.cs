using Amazon.Runtime;
using Bloop.Realtime;
using Microsoft.Extensions.Time.Testing;
using System.Net;
using System.Text.Json;
using Xunit;

namespace Bloop.AWS.AppSync.Tests;

public class AppSyncChannelPublisherTests
{
    private sealed class FakeAppSync : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, JsonElement Body)> Requests { get; } = [];

        public HashSet<string> Refused { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement;
            lock (Requests)
                Requests.Add((request, body));

            return new HttpResponseMessage(
                Refused.Contains(body.GetProperty("channel").GetString()!) ? HttpStatusCode.Forbidden : HttpStatusCode.OK);
        }
    }

    private readonly FakeAppSync _appSync = new();

    private AppSyncChannelPublisher Publisher(Func<CancellationToken, Task<ImmutableCredentials>>? credentials = null) => new(
        new HttpClient(_appSync),
        credentials ?? (_ => Task.FromResult(new ImmutableCredentials("key", "secret", "token"))),
        "events.example.test",
        "eu-west-1",
        new FakeTimeProvider(new DateTimeOffset(2026, 12, 11, 9, 0, 0, TimeSpan.Zero)));

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EachChannel_IsSentTheMessageInASignedRequestOfItsOwn()
    {
        await Publisher().PublishAsync(["/people/a", "/people/b"], """{"kind":"task"}""", Cancellation);

        Assert.Equal(["/people/a", "/people/b"], _appSync.Requests.Select(r => r.Body.GetProperty("channel").GetString()).Order());
        Assert.All(_appSync.Requests, sent =>
        {
            Assert.Equal(HttpMethod.Post, sent.Request.Method);
            Assert.Equal("https://events.example.test/event", sent.Request.RequestUri!.AbsoluteUri);
            Assert.Equal("""{"kind":"task"}""", Assert.Single(sent.Body.GetProperty("events").EnumerateArray()).GetString());
            Assert.StartsWith(
                "AWS4-HMAC-SHA256 Credential=key/20261211/eu-west-1/appsync/aws4_request",
                Assert.Single(sent.Request.Headers.NonValidated["Authorization"]));
        });
    }

    [Fact]
    public async Task AChannelThatIsRefused_IsReported_AndTheOthersAreStillSentTo()
    {
        _appSync.Refused.Add("/people/b");

        var failure = await Assert.ThrowsAsync<ChannelPublishException>(
            () => Publisher().PublishAsync(["/people/a", "/people/b", "/people/c"], "{}", Cancellation));

        Assert.Equal("1 of 3 channels could not be published to: AppSync answered 403", failure.Message);
        Assert.Equal(3, _appSync.Requests.Count);
    }

    [Fact]
    public async Task WithNobodyToTell_NothingIsAskedOfAws()
    {
        await Publisher(_ => throw new InvalidOperationException("no credentials")).PublishAsync([], "{}", Cancellation);

        Assert.Empty(_appSync.Requests);
    }
}
