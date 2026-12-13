using Pulumi;
using Aws = Pulumi.Aws;

namespace Bloop.AWS.Deploy;

public sealed record EventApiArgs(string Prefix, string Namespace, DeployedFunction Authorizer);

public sealed record EventApiResult(Aws.AppSync.Api Api, Aws.AppSync.ChannelNamespace Namespace)
{
    // Where events are published, which is also the name a client signs in to listen by.
    public Output<string> HttpHost => Api.Dns.Apply(dns => dns["HTTP"]);

    // Where clients connect to listen.
    public Output<string> SocketHost => Api.Dns.Apply(dns => dns["REALTIME"]);

    public FunctionPermission PublishPermission => new("appsync:EventPublish", Namespace.ChannelNamespaceArn);
}

// An AppSync event API with one namespace of channels. Clients listen over a WebSocket,
// as far as the authorizer function lets them; only roles of this account granted
// PublishPermission publish.
public static class EventApis
{
    private const string Iam = "AWS_IAM";
    private const string Lambda = "AWS_LAMBDA";

    // AppSync keeps an authorizer's answer by the token it was given, and nothing says the
    // operation or the channel is part of what it is kept under. The same token is sent to
    // connect, which any signed-in person may, and to subscribe, which they may only on a
    // channel of their own, so a kept yes to the first could stand in for the second on
    // someone else's channel. Each answer is therefore used once. Keeping answers would not
    // spare the function a flood of made-up tokens either, as no two of those are the same.
    public const int AuthorizerResultTtlSeconds = 0;

    public static EventApiResult Create(EventApiArgs args, CustomResourceOptions? options = null)
    {
        var api = new Aws.AppSync.Api("events", new Aws.AppSync.ApiArgs
        {
            Name = $"{args.Prefix}-events",
            EventConfig = new Aws.AppSync.Inputs.ApiEventConfigArgs
            {
                AuthProviders =
                {
                    new Aws.AppSync.Inputs.ApiEventConfigAuthProviderArgs { AuthType = Iam },
                    new Aws.AppSync.Inputs.ApiEventConfigAuthProviderArgs
                    {
                        AuthType = Lambda,
                        LambdaAuthorizerConfig = new Aws.AppSync.Inputs.ApiEventConfigAuthProviderLambdaAuthorizerConfigArgs
                        {
                            AuthorizerUri = args.Authorizer.InvokeArn,
                            AuthorizerResultTtlInSeconds = AuthorizerResultTtlSeconds,
                        },
                    },
                },
                ConnectionAuthModes = { new Aws.AppSync.Inputs.ApiEventConfigConnectionAuthModeArgs { AuthType = Lambda } },
                DefaultSubscribeAuthModes = { new Aws.AppSync.Inputs.ApiEventConfigDefaultSubscribeAuthModeArgs { AuthType = Lambda } },
                DefaultPublishAuthModes = { new Aws.AppSync.Inputs.ApiEventConfigDefaultPublishAuthModeArgs { AuthType = Iam } },
            },
        }, options);

        var permission = new Aws.Lambda.PermissionArgs
        {
            Action = "lambda:InvokeFunction",
            Function = args.Authorizer.Function.Name,
            Principal = "appsync.amazonaws.com",
            SourceArn = api.ApiArn,
        };

        if (args.Authorizer.Qualifier is { } qualifier)
            permission.Qualifier = qualifier;

        new Aws.Lambda.Permission($"{args.Authorizer.Definition.Name}-events-permission", permission, options);

        var channels = new Aws.AppSync.ChannelNamespace($"events-{args.Namespace}", new Aws.AppSync.ChannelNamespaceArgs
        {
            ApiId = api.ApiId,
            Name = args.Namespace,
        }, options);

        return new EventApiResult(api, channels);
    }
}
