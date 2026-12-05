using Pulumi;
using Aws = Pulumi.Aws;

namespace Bloop.AWS.Deploy;

public sealed record HttpApiArgs(
    string Prefix,
    IReadOnlyList<string>? AllowedOrigins = null,
    int ThrottlingRatePerSecond = 50,
    int ThrottlingBurst = 100);

// An HTTP API with one explicit route per route key, so nothing is reachable that a
// function did not declare. The API is created before its routes because the functions
// behind them may need to be told its address.
public static class HttpApi
{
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
                AllowHeaders = { "authorization", "content-type" },
                MaxAge = 3600,
            };
        }

        var api = new Aws.ApiGatewayV2.Api("api", apiArgs, options);

        new Aws.ApiGatewayV2.Stage("default-stage", new Aws.ApiGatewayV2.StageArgs
        {
            ApiId = api.Id,
            Name = "$default",
            AutoDeploy = true,
            DefaultRouteSettings = new Aws.ApiGatewayV2.Inputs.StageDefaultRouteSettingsArgs
            {
                ThrottlingRateLimit = args.ThrottlingRatePerSecond,
                ThrottlingBurstLimit = args.ThrottlingBurst,
            },
        }, options);

        return api;
    }

    public static void Route(
        Aws.ApiGatewayV2.Api api, IReadOnlyList<DeployedFunction> functions, CustomResourceOptions? options = null)
    {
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
                new Aws.ApiGatewayV2.Route($"{name}-{Slug(routeKey)}-route", new Aws.ApiGatewayV2.RouteArgs
                {
                    ApiId = api.Id,
                    RouteKey = routeKey,
                    Target = integration.Id.Apply(id => $"integrations/{id}"),
                }, options);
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
    }

    private static string Slug(string routeKey) =>
        new string(routeKey.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray())
            .Replace("--", "-")
            .Trim('-');
}
