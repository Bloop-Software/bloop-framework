using Amazon.Lambda.Serialization.SystemTextJson;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.Text;
using Xunit;

namespace Bloop.AWS.Lambda.Tests;

public class ChannelAuthorizerTests
{
    private sealed class Asked
    {
        public List<ChannelRequest> Requests { get; } = [];
    }

    private sealed class Authorizer(Asked asked, Func<ChannelRequest, bool> decide) : ChannelAuthorizerHandler
    {
        public override void ConfigureServices(IServiceCollection services, IConfiguration configuration)
        {
        }

        protected override Task<bool> IsAllowedAsync(
            IServiceProvider services, ChannelRequest request, CancellationToken cancellationToken)
        {
            asked.Requests.Add(request);
            return Task.FromResult(decide(request));
        }
    }

    private readonly Asked _asked = new();

    // As Lambda would: the event and the answer both go through the function's serializer.
    private async Task<string> InvokeAsync(string authorizerEvent, Func<ChannelRequest, bool> decide)
    {
        var serializer = new DefaultLambdaJsonSerializer();
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(authorizerEvent));
        var answer = await new Authorizer(_asked, decide)
            .Handle(serializer.Deserialize<ChannelAuthorizerEvent>(input), new TestLambdaContext());

        using var output = new MemoryStream();
        serializer.Serialize(answer, output);
        return Encoding.UTF8.GetString(output.ToArray());
    }

    private static string Event(string operation, string channel) => $$"""
        {
            "authorizationToken": "a-token",
            "requestContext": {
                "apiId": "an-api",
                "accountId": "111122223333",
                "requestId": "a-request",
                "operation": "{{operation}}",
                "channelNamespaceName": null,
                "channel": {{channel}}
            },
            "requestHeaders": { "host": "events.example.test" }
        }
        """;

    [Theory]
    [InlineData("EVENT_CONNECT", "null", ChannelOperation.Connect, null)]
    [InlineData("EVENT_SUBSCRIBE", "\"/people/a\"", ChannelOperation.Subscribe, "/people/a")]
    [InlineData("EVENT_PUBLISH", "\"/people/a\"", ChannelOperation.Publish, "/people/a")]
    [InlineData("EVENT_SOMETHING_NEW", "null", ChannelOperation.Unknown, null)]
    public async Task WhatAppSyncAsks_ReachesTheDecision_AndItsAnswerIsNotKept(
        string operation, string channel, ChannelOperation expected, string? expectedChannel)
    {
        var answer = await InvokeAsync(Event(operation, channel), _ => true);

        Assert.Equal("""{"isAuthorized":true,"ttlOverride":0}""", answer);
        Assert.Equal(new ChannelRequest("a-token", expected, expectedChannel), Assert.Single(_asked.Requests));
    }

    [Fact]
    public async Task ARefusal_IsAnswered()
    {
        Assert.Equal(
            """{"isAuthorized":false,"ttlOverride":0}""", await InvokeAsync(Event("EVENT_CONNECT", "null"), _ => false));
    }

    [Fact]
    public async Task AnEventWithNothingInIt_IsStillDecided()
    {
        await InvokeAsync("{}", _ => false);

        Assert.Equal(new ChannelRequest("", ChannelOperation.Unknown, null), Assert.Single(_asked.Requests));
    }

    [Fact]
    public void TheToken_IsNeverPrinted()
    {
        Assert.DoesNotContain("a-token", new ChannelRequest("a-token", ChannelOperation.Connect, null).ToString());
        Assert.DoesNotContain("a-token", new ChannelAuthorizerEvent("a-token", null).ToString());
    }
}
