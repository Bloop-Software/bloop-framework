using Amazon.Lambda.Core;
using Amazon.Lambda.Serialization.SystemTextJson;
using System.Text;
using System.Text.Json.Serialization;

namespace Bloop.AWS.Lambda;

public enum ChannelOperation
{
    Unknown,
    Connect,
    Subscribe,
    Publish,
}

// Channel is null when connecting, which is not yet about any channel. A subscription may
// ask for several at once with a wildcard, so it is allowed only by matching it exactly.
public sealed record ChannelRequest([property: Sensitive] string Token, ChannelOperation Operation, string? Channel)
{
    private bool PrintMembers(StringBuilder builder) => SensitiveMembers.Print(this, builder);
}

// Decides who may connect to an AppSync event API and listen on its channels. AppSync
// asks once to connect and again for each subscription, and takes a failure for a no.
public abstract class ChannelAuthorizerHandler : LambdaHost
{
    protected abstract Task<bool> IsAllowedAsync(
        IServiceProvider services, ChannelRequest request, CancellationToken cancellationToken);

    [LambdaSerializer(typeof(DefaultLambdaJsonSerializer))]
    public Task<ChannelAuthorizerResponse> Handle(ChannelAuthorizerEvent authorizerEvent, ILambdaContext context) =>
        InvokeAsync(context, CancellationToken.None, describeRequest: null, async (services, cancellationToken) =>
        {
            var request = new ChannelRequest(
                authorizerEvent.AuthorizationToken ?? "",
                authorizerEvent.RequestContext?.Operation switch
                {
                    "EVENT_CONNECT" => ChannelOperation.Connect,
                    "EVENT_SUBSCRIBE" => ChannelOperation.Subscribe,
                    "EVENT_PUBLISH" => ChannelOperation.Publish,
                    _ => ChannelOperation.Unknown,
                },
                authorizerEvent.RequestContext?.Channel);

            return new ChannelAuthorizerResponse(await IsAllowedAsync(services, request, cancellationToken));
        });
}

public sealed record ChannelAuthorizerEvent(
    [property: JsonPropertyName("authorizationToken"), Sensitive] string? AuthorizationToken,
    [property: JsonPropertyName("requestContext")] ChannelAuthorizerContext? RequestContext)
{
    private bool PrintMembers(StringBuilder builder) => SensitiveMembers.Print(this, builder);
}

public sealed record ChannelAuthorizerContext(
    [property: JsonPropertyName("operation")] string? Operation,
    [property: JsonPropertyName("channel")] string? Channel);

// The answer is not kept for later requests, so one that comes after the person has
// signed out is decided afresh.
public sealed record ChannelAuthorizerResponse(
    [property: JsonPropertyName("isAuthorized")] bool IsAuthorized,
    [property: JsonPropertyName("ttlOverride")] int SecondsToKeep = 0);
