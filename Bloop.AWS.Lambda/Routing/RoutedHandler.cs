using Amazon.Lambda.APIGatewayEvents;
using Amazon.Lambda.Core;
using Amazon.Lambda.Serialization.SystemTextJson;
using Bloop.WebApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using System.Net;

namespace Bloop.AWS.Lambda.Routing;

// Serves every endpoint of one feature from a single Lambda function. The gateway
// forwards the feature's whole path prefix here and the handler routes internally.
public abstract class RoutedHandler : LambdaHost
{
    private RouteBuilder? _routes;

    protected abstract void MapRoutes(RouteBuilder routes);

    // The routes this handler serves, so a deployment's route list can be checked against them.
    public IReadOnlyList<string> RouteKeys => GetRoutes().Keys;

    protected override bool IsAnswerForTheCaller(Exception exception) => exception is WebApiException;

    // A route mapped twice fails here, as the handler starts, rather than on a request.
    private protected override void Prepare() => GetRoutes();

    // Declared on the method so that it applies whichever assembly the deriving handler
    // lives in; no handler project needs its own serializer declaration.
    [LambdaSerializer(typeof(DefaultLambdaJsonSerializer))]
    public Task<APIGatewayHttpApiV2ProxyResponse> Handle(GatewayEvent request, ILambdaContext context) =>
        HandleAsync(request, context, CancellationToken.None);

    public async Task<APIGatewayHttpApiV2ProxyResponse> HandleAsync(
        GatewayEvent request, ILambdaContext context, CancellationToken cancellationToken)
    {
        RouteMatch? match = null;

        try
        {
            return await InvokeAsync(
                context,
                cancellationToken,
                requestContext =>
                {
                    // Before anything is decided or resolved for the request: one that came
                    // round the front is given the refusal and nothing else.
                    var front = RootServices.GetService<IOptions<OriginOptions>>()?.Value is { IsOn: true } origin ? origin : null;
                    if (front?.IsCarriedBy(request) == false)
                        throw new WebApiException(HttpStatusCode.Forbidden, "Forbidden");

                    requestContext.IpAddress =
                        (front == null ? null : OriginOptions.CallerAddress(request)) ?? request.ResolvedSourceIp;
                    requestContext.UserAgent = request.GetHeader("User-Agent");

                    // Decided here, before the request resolves anything else from its scope:
                    // what is resolved may depend on it, as where data is read from does.
                    match = request.ResolvedMethod is { } method
                        ? GetRoutes().Match(method, request.ResolveRouteSegments())
                        : null;
                    requestContext.AcceptsStaleReads = match?.Route is { OnlyReads: true }
                        && request.GetHeader(FreshRead.Header)?.Trim() != FreshRead.Requested;
                },
                async (services, invocationCancelled) =>
                {
                    var method = request.ResolvedMethod
                        ?? throw new WebApiException("Request method is missing");

                    if (match?.Route == null)
                    {
                        throw match is { PathMatched: true }
                            ? new WebApiException(HttpStatusCode.MethodNotAllowed, "Method not allowed")
                            : new WebApiException(HttpStatusCode.NotFound, "Not found");
                    }

                    var result = await match.Route.Handler(
                        new ApiRequest(services, request, method, match.Values, invocationCancelled));
                    return result.ToGatewayResponse();
                });
        }
        catch (WebApiException ex)
        {
            return GatewayResponses.Error(ex.StatusCode, ex.Message, ex.Code);
        }
        catch (OperationCanceledException)
        {
            return GatewayResponses.Error(HttpStatusCode.ServiceUnavailable, "The request did not complete in time");
        }
        catch (Exception)
        {
            return GatewayResponses.Error(HttpStatusCode.InternalServerError, "An error occurred");
        }
    }

    private RouteBuilder GetRoutes()
    {
        if (_routes == null)
        {
            var routes = new RouteBuilder();
            MapRoutes(routes);
            _routes = routes;
        }

        return _routes;
    }
}
