using Amazon.Lambda.APIGatewayEvents;
using Amazon.Lambda.Core;
using Amazon.Lambda.Serialization.SystemTextJson;
using Bloop.WebApi;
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
        try
        {
            return await InvokeAsync(
                context,
                cancellationToken,
                requestContext =>
                {
                    requestContext.IpAddress = request.ResolvedSourceIp;
                    requestContext.UserAgent = request.GetHeader("User-Agent");
                },
                async (services, invocationCancelled) =>
                {
                    var method = request.ResolvedMethod
                        ?? throw new WebApiException("Request method is missing");

                    var match = GetRoutes().Match(method, request.ResolveRouteSegments());
                    if (match.Route == null)
                    {
                        throw match.PathMatched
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
