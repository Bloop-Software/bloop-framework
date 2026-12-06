using Amazon.Lambda.APIGatewayEvents;
using Bloop.AWS.Lambda.Routing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Text;

namespace Bloop.AWS.Lambda.LocalHost;

// Hosts Lambda handlers inside Kestrel, for local debugging and for self-hosted
// deployments that run without Lambda. All handlers share the host's one container, and
// each HTTP request is translated into the HTTP API v2 event a handler receives in AWS.
public static class LambdaHostingExtensions
{
    private static readonly string[] TextContentTypes = ["text/", "application/json", "application/xml", "application/x-www-form-urlencoded"];

    // Lambda refuses a synchronous invocation whose request is larger than this, so the
    // host refuses it too rather than accept locally what would fail in AWS.
    public const long MaxRequestBodySize = 6 * 1024 * 1024;

    extension(IServiceCollection services)
    {
        // Adds what the handler declares in ConfigureServices to the host's container.
        public IServiceCollection AddLambdaHandler(LambdaHost handler, IConfiguration configuration)
        {
            services.AddLambdaHostServices();
            handler.ConfigureServices(services, configuration);
            return services;
        }

        // Runs a scheduled handler on a timer, standing in for an EventBridge schedule.
        public IServiceCollection AddScheduledLambda(
            ScheduledHandler handler, IConfiguration configuration, string name, TimeSpan interval)
        {
            services.AddLambdaHandler(handler, configuration);
            services.AddSingleton<IHostedService>(provider => new ScheduledLambdaService(
                handler, name, interval, provider, provider.GetRequiredService<ILoggerFactory>().CreateLogger(name)));
            return services;
        }
    }

    extension(IEndpointRouteBuilder endpoints)
    {
        public void MapLambda(string pathPrefix, string functionName, RoutedHandler handler)
        {
            handler.UseServices(endpoints.ServiceProvider);

            var prefix = "/" + pathPrefix.Trim('/');
            endpoints.Map(prefix, context => InvokeAsync(context, functionName, handler));
            endpoints.Map(prefix + "/{**rest}", context => InvokeAsync(context, functionName, handler));
        }
    }

    private static async Task InvokeAsync(HttpContext httpContext, string functionName, RoutedHandler handler)
    {
        var bodyLimit = httpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (bodyLimit is { IsReadOnly: false })
            bodyLimit.MaxRequestBodySize = MaxRequestBodySize;

        GatewayEvent request;
        try
        {
            request = await ToGatewayEventAsync(httpContext);
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            await WriteAsync(httpContext, GatewayResponses.Error(HttpStatusCode.RequestEntityTooLarge, "The request body is too large"));
            return;
        }

        var logger = httpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(functionName);
        var lambdaContext = new LocalLambdaContext(functionName, httpContext.TraceIdentifier, logger);

        var response = await handler.HandleAsync(request, lambdaContext, httpContext.RequestAborted);

        await WriteAsync(httpContext, response);
    }

    private static async Task WriteAsync(HttpContext httpContext, APIGatewayHttpApiV2ProxyResponse response)
    {
        httpContext.Response.StatusCode = response.StatusCode;

        if (response.Headers != null)
            foreach (var header in response.Headers)
                httpContext.Response.Headers[header.Key] = header.Value;

        if (string.IsNullOrEmpty(response.Body))
            return;

        var body = response.IsBase64Encoded
            ? Convert.FromBase64String(response.Body)
            : Encoding.UTF8.GetBytes(response.Body);
        await httpContext.Response.Body.WriteAsync(body, httpContext.RequestAborted);
    }

    private static async Task<GatewayEvent> ToGatewayEventAsync(HttpContext httpContext)
    {
        var request = httpContext.Request;
        var (body, isBase64) = await ReadBodyAsync(httpContext);

        var path = RawPath(httpContext);

        return new GatewayEvent
        {
            RawPath = path,
            RawQueryString = request.QueryString.HasValue ? request.QueryString.Value![1..] : "",
            Headers = request.Headers.ToDictionary(
                h => h.Key.ToLowerInvariant(), h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase),
            QueryStringParameters = request.Query.Count == 0
                ? null
                : request.Query.ToDictionary(q => q.Key, q => q.Value.ToString()),
            Body = body,
            IsBase64Encoded = isBase64,
            RouteKey = $"{request.Method} {path}",
            RequestContext = new GatewayRequestContext
            {
                Stage = "$default",
                Http = new GatewayRequestHttp
                {
                    Method = request.Method,
                    Path = path,
                    SourceIp = httpContext.Connection.RemoteIpAddress?.ToString(),
                },
            },
        };
    }

    // API Gateway hands over the path still percent-encoded, and the handler decodes each
    // segment itself. ASP.NET's own path is already decoded, all but "%2F", which leaves
    // an encoded "/" indistinguishable from an encoded "%2F"; the request target as sent
    // is passed instead. A server that does not report it, such as the test server, gets
    // its decoded path encoded again in full, so nothing is ever decoded twice.
    private static string RawPath(HttpContext httpContext)
    {
        var target = httpContext.Features.Get<IHttpRequestFeature>()?.RawTarget;
        if (!string.IsNullOrEmpty(target) && target[0] == '/')
        {
            var query = target.IndexOf('?');
            return query < 0 ? target : target[..query];
        }

        var request = httpContext.Request;
        var path = request.PathBase.Add(request.Path).Value ?? "";
        return "/" + string.Join('/', path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
    }

    // Content-Length is absent on chunked and HTTP/2 requests, so whether a body exists is
    // asked of the server rather than inferred from that header.
    private static async Task<(string? Body, bool IsBase64Encoded)> ReadBodyAsync(HttpContext httpContext)
    {
        if (httpContext.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody != true)
            return (null, false);

        using var buffer = new MemoryStream();
        await httpContext.Request.Body.CopyToAsync(buffer, httpContext.RequestAborted);
        if (buffer.Length == 0)
            return (null, false);

        var contentType = httpContext.Request.ContentType ?? "";
        var isText = contentType.Length == 0
            || TextContentTypes.Any(t => contentType.StartsWith(t, StringComparison.OrdinalIgnoreCase))
            || contentType.Contains("+json", StringComparison.OrdinalIgnoreCase);

        return isText
            ? (Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length), false)
            : (Convert.ToBase64String(buffer.GetBuffer(), 0, (int)buffer.Length), true);
    }

    private sealed class ScheduledLambdaService(
        ScheduledHandler handler, string name, TimeSpan interval, IServiceProvider services, ILogger logger)
        : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            handler.UseServices(services);
            using var timer = new PeriodicTimer(interval);

            try
            {
                // Once as the host starts, so a job that runs daily is not put off by
                // every restart, and then on the timer.
                do
                {
                    try
                    {
                        await handler.RunAsync(
                            new LocalLambdaContext(name, Guid.NewGuid().ToString("N"), logger), stoppingToken);
                    }
                    catch (Exception) when (!stoppingToken.IsCancellationRequested)
                    {
                        // Already logged by the handler; the next tick tries again.
                    }
                }
                while (await timer.WaitForNextTickAsync(stoppingToken));
            }
            catch (OperationCanceledException)
            {
            }
        }
    }
}
