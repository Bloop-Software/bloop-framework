using Pulumi;
using Aws = Pulumi.Aws;

namespace Bloop.AWS.Deploy;

// How many requests a second one route takes from all callers together, and how many at once.
public sealed record RouteThrottle(int RatePerSecond, int Burst);

// ThrottlingRatePerSecond and ThrottlingBurst apply to every route that RouteThrottles,
// keyed by route key, does not name. A limit is one bucket shared by everyone who calls
// the route: it bounds what a flood can cost and how much of the functions it can take
// up, and it cannot tell one caller from another. AllowedHeaders are request headers a
// browser may send besides the usual two. AccessLogRetentionDays is how long the record of
// each request is kept.
public sealed record HttpApiArgs(
    string Prefix,
    IReadOnlyList<string>? AllowedOrigins = null,
    int ThrottlingRatePerSecond = 50,
    int ThrottlingBurst = 100,
    string? DomainName = null,
    Input<string>? ZoneId = null,
    IReadOnlyDictionary<string, RouteThrottle>? RouteThrottles = null,
    IReadOnlyList<string>? AllowedHeaders = null,
    int AccessLogRetentionDays = 90);

// An HTTP API with one explicit route per route key, so nothing is reachable that a
// function did not declare. The API is created before its routes because the functions
// behind them may need to be told its address. With DomainName, a name in the Route 53
// zone ZoneId, the API is served there too; its own execute-api address keeps working.
// An API that callers reach through ApiFirewall is given no DomainName here: the
// firewall answers at the name instead.
public static class HttpApi
{
    // The certificate and the record are the same resources whether the gateway answers
    // at the domain or a firewall in front of it does. Changing between the two then
    // moves the one record, so the name is never without an address, and leaves the
    // record that proves the certificate where it is.
    internal const string DomainResourceName = "api";

    // One line per request, throttled ones included. The route key stands in for the
    // path, which can carry an invitation code, and nothing a caller writes freely, such
    // as the user agent, is included, so a line cannot be made to say something else.
    public const string AccessLogFormat =
        """{"time":"$context.requestTime","requestId":"$context.requestId","ip":"$context.identity.sourceIp","method":"$context.httpMethod","route":"$context.routeKey","status":"$context.status","latencyMs":"$context.responseLatency","bytes":"$context.responseLength","error":"$context.integrationErrorMessage"}""";

    public static Aws.ApiGatewayV2.Api Create(HttpApiArgs args, CustomResourceOptions? options = null)
    {
        var apiArgs = new Aws.ApiGatewayV2.ApiArgs
        {
            Name = $"{args.Prefix}-api",
            ProtocolType = "HTTP",
        };

        if (args.AllowedOrigins is { Count: > 0 } origins)
        {
            apiArgs.CorsConfiguration = new Aws.ApiGatewayV2.Inputs.ApiCorsConfigurationArgs
            {
                AllowOrigins = origins.ToList(),
                AllowMethods = { "GET", "POST", "PUT", "PATCH", "DELETE" },
                AllowHeaders = new[] { "authorization", "content-type" }
                    .Concat((args.AllowedHeaders ?? []).Select(header => header.ToLowerInvariant()))
                    .Distinct()
                    .ToList(),
                MaxAge = 3600,
            };
        }

        return new Aws.ApiGatewayV2.Api("api", apiArgs, options);
    }

    // A route's own limit can only be set once the route exists, so the stage follows the
    // routes. An HTTP API writes its request log with permissions AWS sets up on the log
    // group when the stage is given it, so whoever deploys must be allowed to deliver logs.
    private static Aws.ApiGatewayV2.Stage CreateStage(
        HttpApiArgs args, Aws.ApiGatewayV2.Api api, IReadOnlyList<Resource> routes, CustomResourceOptions? options)
    {
        var accessLog = new Aws.CloudWatch.LogGroup("api-access-logs", new Aws.CloudWatch.LogGroupArgs
        {
            Name = $"/aws/vendedlogs/{args.Prefix}-api-access",
            RetentionInDays = args.AccessLogRetentionDays,
        }, options);

        var stageArgs = new Aws.ApiGatewayV2.StageArgs
        {
            ApiId = api.Id,
            Name = "$default",
            AutoDeploy = true,
            DefaultRouteSettings = new Aws.ApiGatewayV2.Inputs.StageDefaultRouteSettingsArgs
            {
                ThrottlingRateLimit = args.ThrottlingRatePerSecond,
                ThrottlingBurstLimit = args.ThrottlingBurst,
            },
            AccessLogSettings = new Aws.ApiGatewayV2.Inputs.StageAccessLogSettingsArgs
            {
                DestinationArn = accessLog.Arn,
                Format = AccessLogFormat,
            },
        };

        foreach (var (routeKey, throttle) in (args.RouteThrottles ?? new Dictionary<string, RouteThrottle>())
            .OrderBy(throttle => throttle.Key, StringComparer.Ordinal))
        {
            stageArgs.RouteSettings.Add(new Aws.ApiGatewayV2.Inputs.StageRouteSettingArgs
            {
                RouteKey = routeKey,
                ThrottlingRateLimit = throttle.RatePerSecond,
                ThrottlingBurstLimit = throttle.Burst,
            });
        }

        return new Aws.ApiGatewayV2.Stage("default-stage", stageArgs, Dependencies.After(options, [.. routes]));
    }

    private static void ServeAt(
        Aws.ApiGatewayV2.Api api, Aws.ApiGatewayV2.Stage stage, string domainName, Input<string> zoneId, CustomResourceOptions? options)
    {
        var certificateArn = Certificates.CreateValidated(DomainResourceName, domainName, zoneId, options: options);

        var domain = new Aws.ApiGatewayV2.DomainName("api-domain", new Aws.ApiGatewayV2.DomainNameArgs
        {
            Domain = domainName,
            DomainNameConfiguration = new Aws.ApiGatewayV2.Inputs.DomainNameDomainNameConfigurationArgs
            {
                CertificateArn = certificateArn,
                EndpointType = "REGIONAL",
                SecurityPolicy = "TLS_1_2",
            },
        }, options);

        var mapping = new Aws.ApiGatewayV2.ApiMapping("api-domain-mapping", new Aws.ApiGatewayV2.ApiMappingArgs
        {
            ApiId = api.Id,
            DomainName = domain.Id,
            Stage = stage.Name,
        }, options);

        // The name points here only once the API answers here, with its routes and the
        // functions behind them as this deployment leaves them.
        Alias(
            domainName,
            zoneId,
            domain.DomainNameConfiguration.Apply(c => c.TargetDomainName!),
            domain.DomainNameConfiguration.Apply(c => c.HostedZoneId!),
            Dependencies.After(options, mapping));
    }

    internal static Aws.Route53.Record Alias(
        string domainName, Input<string> zoneId, Input<string> target, Input<string> targetZoneId, CustomResourceOptions? options) =>
        new($"{DomainResourceName}-domain-a", new Aws.Route53.RecordArgs
        {
            ZoneId = zoneId,
            Name = domainName,
            Type = "A",
            Aliases =
            {
                new Aws.Route53.Inputs.RecordAliasArgs
                {
                    Name = target,
                    ZoneId = targetZoneId,
                    EvaluateTargetHealth = false,
                },
            },
        }, options);

    // The routes of every function, and then the stage that serves them.
    public static Aws.ApiGatewayV2.Stage Route(
        HttpApiArgs args, Aws.ApiGatewayV2.Api api, IReadOnlyList<DeployedFunction> functions,
        CustomResourceOptions? options = null)
    {
        // AWS refuses a limit for a route that is not there, half-way through a deployment.
        var routeKeys = functions.SelectMany(f => f.Definition.RouteKeys ?? []).ToHashSet(StringComparer.Ordinal);
        if ((args.RouteThrottles?.Keys ?? []).FirstOrDefault(key => !routeKeys.Contains(key)) is { } unknown)
            throw new ArgumentException($"There is a limit for the route '{unknown}', which no function serves", nameof(args));

        if (args.ThrottlingRatePerSecond < 1 || args.ThrottlingBurst < 1
            || (args.RouteThrottles?.Values ?? []).Any(throttle => throttle.RatePerSecond < 1 || throttle.Burst < 1))
            throw new ArgumentException("A route's limits must be 1 or more: AWS reads 0 as turning every request away", nameof(args));

        var routes = new List<Resource>();

        foreach (var function in functions.Where(f => f.Definition.RouteKeys is { Count: > 0 }))
        {
            var name = function.Definition.Name;

            var integration = new Aws.ApiGatewayV2.Integration($"{name}-integration",
                new Aws.ApiGatewayV2.IntegrationArgs
                {
                    ApiId = api.Id,
                    IntegrationType = "AWS_PROXY",
                    IntegrationUri = function.InvokeArn,
                    PayloadFormatVersion = "2.0",
                }, options);

            foreach (var routeKey in function.Definition.RouteKeys!)
            {
                routes.Add(new Aws.ApiGatewayV2.Route($"{name}-{Slug(routeKey)}-route", new Aws.ApiGatewayV2.RouteArgs
                {
                    ApiId = api.Id,
                    RouteKey = routeKey,
                    Target = integration.Id.Apply(id => $"integrations/{id}"),
                }, options));
            }

            var permission = new Aws.Lambda.PermissionArgs
            {
                Action = "lambda:InvokeFunction",
                Function = function.Function.Name,
                Principal = "apigateway.amazonaws.com",
                SourceArn = api.ExecutionArn.Apply(arn => $"{arn}/*/*"),
            };

            if (function.Qualifier != null)
                permission.Qualifier = function.Qualifier;

            new Aws.Lambda.Permission($"{name}-api-permission", permission, options);
        }

        var stage = CreateStage(args, api, routes, options);

        if (args.DomainName is { Length: > 0 } domainName)
        {
            var zoneId = args.ZoneId ?? throw new ArgumentException("A domain name needs the zone it is in", nameof(args));
            ServeAt(api, stage, domainName, zoneId, options);
        }

        return stage;
    }

    private static string Slug(string routeKey) =>
        new string(routeKey.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray())
            .Replace("--", "-")
            .Trim('-');
}
