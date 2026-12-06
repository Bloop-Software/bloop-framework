namespace Bloop.AWS.Lambda.Routing;

internal sealed record Route(string Method, RouteTemplate Template, Func<ApiRequest, Task<ApiResult>> Handler);

internal sealed record RouteMatch(Route? Route, IReadOnlyDictionary<string, string> Values, bool PathMatched)
{
    public static readonly RouteMatch NotFound =
        new(null, new Dictionary<string, string>(), PathMatched: false);
}

public sealed class RouteBuilder
{
    private readonly List<Route> _routes = [];

    // What is mapped, as API Gateway route keys such as "GET /sites/{siteId}".
    public IReadOnlyList<string> Keys => [.. _routes.Select(r => $"{r.Method} {r.Template.Text}")];

    public RouteBuilder Map(string method, string template, Func<ApiRequest, Task<ApiResult>> handler)
    {
        var route = new Route(method.ToUpperInvariant(), RouteTemplate.Parse(template), handler);

        var mapped = _routes.FirstOrDefault(r => r.Method == route.Method && r.Template.Shape == route.Template.Shape);
        if (mapped != null)
            throw new InvalidOperationException(
                $"Route '{route.Method} {template}' is already mapped as '{mapped.Method} {mapped.Template.Text}'");

        _routes.Add(route);
        return this;
    }

    public RouteBuilder Get(string template, Func<ApiRequest, Task<ApiResult>> handler) =>
        Map("GET", template, handler);

    public RouteBuilder Post(string template, Func<ApiRequest, Task<ApiResult>> handler) =>
        Map("POST", template, handler);

    public RouteBuilder Put(string template, Func<ApiRequest, Task<ApiResult>> handler) =>
        Map("PUT", template, handler);

    public RouteBuilder Patch(string template, Func<ApiRequest, Task<ApiResult>> handler) =>
        Map("PATCH", template, handler);

    public RouteBuilder Delete(string template, Func<ApiRequest, Task<ApiResult>> handler) =>
        Map("DELETE", template, handler);

    public RouteBuilder Post<TBody>(string template, Func<ApiRequest, TBody, Task<ApiResult>> handler) =>
        Map("POST", template, request => handler(request, request.ReadBody<TBody>()));

    public RouteBuilder Put<TBody>(string template, Func<ApiRequest, TBody, Task<ApiResult>> handler) =>
        Map("PUT", template, request => handler(request, request.ReadBody<TBody>()));

    public RouteBuilder Patch<TBody>(string template, Func<ApiRequest, TBody, Task<ApiResult>> handler) =>
        Map("PATCH", template, request => handler(request, request.ReadBody<TBody>()));

    internal RouteMatch Match(string method, string[] pathSegments)
    {
        Route? best = null;
        IReadOnlyDictionary<string, string>? bestValues = null;
        var pathMatched = false;

        foreach (var route in _routes)
        {
            if (!route.Template.TryMatch(pathSegments, out var values))
                continue;

            pathMatched = true;

            if (!route.Method.Equals(method, StringComparison.OrdinalIgnoreCase))
                continue;

            if (best == null || route.Template.IsMoreSpecificThan(best.Template))
            {
                best = route;
                bestValues = values;
            }
        }

        if (best != null)
            return new RouteMatch(best, bestValues!, PathMatched: true);

        return pathMatched ? RouteMatch.NotFound with { PathMatched = true } : RouteMatch.NotFound;
    }
}
