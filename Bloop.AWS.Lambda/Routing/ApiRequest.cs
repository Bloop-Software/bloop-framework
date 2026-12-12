using Bloop.WebApi;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Security.Claims;
using System.Text.Json;

namespace Bloop.AWS.Lambda.Routing;

public sealed class ApiRequest
{
    private const string BearerScheme = "Bearer ";
    private const string SubjectClaim = "sub";

    private (Dictionary<string, string> Values, Dictionary<string, List<string>> Items)? _query;
    private IReadOnlyDictionary<string, string>? _form;
    private ClaimsPrincipal? _principal;

    internal ApiRequest(
        IServiceProvider services,
        GatewayEvent gateway,
        string method,
        IReadOnlyDictionary<string, string> routeValues,
        CancellationToken cancellationToken)
    {
        Services = services;
        Gateway = gateway;
        Method = method;
        RouteValues = routeValues;
        CancellationToken = cancellationToken;
    }

    public IServiceProvider Services { get; }

    public GatewayEvent Gateway { get; }

    public string Method { get; }

    // Cancelled when the caller disconnects or the invocation is about to run out of time.
    public CancellationToken CancellationToken { get; }

    public string Path => Gateway.ResolvedPath ?? "/";

    public IReadOnlyDictionary<string, string> RouteValues { get; }

    // Each parameter's value, decoded. A parameter given more than once has its values
    // joined with commas.
    public IReadOnlyDictionary<string, string> Query => (_query ??= ReadQuery()).Values;

    public string Route(string name) =>
        RouteValues.TryGetValue(name, out var value)
            ? value
            : throw new InvalidOperationException($"Route parameter '{name}' is not part of the matched route");

    public Guid RouteGuid(string name) =>
        Guid.TryParse(Route(name), out var value)
            ? value
            : throw new WebApiException($"Route parameter '{name}' is invalid");

    public string? Header(string name) => Gateway.GetHeader(name);

    public string? Cookie(string name) => Gateway.GetCookie(name);

    public T BindQuery<T>() => QueryBinder.Bind<T>(Query, (_query ??= ReadQuery()).Items);

    // The fields of an application/x-www-form-urlencoded body, as an HTML form posts them.
    public IReadOnlyDictionary<string, string> Form => _form ??= ParsePairs(
        Header("Content-Type")?.StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase) == true
            ? Gateway.ResolvedBody
            : null);

    public T ReadBody<T>()
    {
        var body = Gateway.ResolvedBody;
        if (string.IsNullOrWhiteSpace(body))
            throw new WebApiException("Request body is required");

        try
        {
            return JsonSerializer.Deserialize<T>(body, GatewayResponses.JsonOptions)
                ?? throw new WebApiException("Request body is required");
        }
        catch (JsonException)
        {
            throw new WebApiException("Invalid request body");
        }
    }

    // Authentication is never optional once a route asks for it: without a registered
    // authenticator the request fails rather than being let through.
    public async Task<ClaimsPrincipal> RequirePrincipalAsync()
    {
        if (_principal != null)
            return _principal;

        var header = Header("Authorization");
        if (string.IsNullOrEmpty(header) || !header.StartsWith(BearerScheme, StringComparison.OrdinalIgnoreCase))
            throw new WebApiException(HttpStatusCode.Unauthorized, "Authentication required");

        var authenticator = Services.GetService<IBearerAuthenticator>()
            ?? throw new InvalidOperationException(
                "No IBearerAuthenticator is registered, so authenticated routes cannot be served");

        return _principal = await authenticator.AuthenticateAsync(header[BearerScheme.Length..], CancellationToken);
    }

    public async Task<Guid> RequireUserIdAsync()
    {
        var principal = await RequirePrincipalAsync();
        var subject = principal.FindFirst(SubjectClaim)?.Value ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;

        return Guid.TryParse(subject, out var userId)
            ? userId
            : throw new WebApiException(HttpStatusCode.Unauthorized, "Invalid token");
    }

    // Items are the separate values of a list parameter, split on the commas the caller
    // wrote. Only the raw query string can tell those from an encoded comma inside a value,
    // so the gateway's decoded parameters are used only when it is missing, as in v1 events.
    private (Dictionary<string, string> Values, Dictionary<string, List<string>> Items) ReadQuery()
    {
        var items = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        if (Gateway.RawQueryString != null || Gateway.QueryStringParameters == null)
            return (ParsePairs(Gateway.RawQueryString?.TrimStart('?'), items), items);

        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in Gateway.QueryStringParameters)
        {
            values[pair.Key] = pair.Value;
            items[pair.Key] = [.. pair.Value.Split(',')];
        }

        return (values, items);
    }

    private static Dictionary<string, string> ParsePairs(string? encoded, Dictionary<string, List<string>>? items = null)
    {
        var pairs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var pair in (encoded ?? "").Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=');
            var key = Decode(separator < 0 ? pair : pair[..separator]);
            var encodedValue = separator < 0 ? "" : pair[(separator + 1)..];
            var value = Decode(encodedValue);

            pairs[key] = pairs.TryGetValue(key, out var existing) ? $"{existing},{value}" : value;

            if (items != null)
            {
                if (!items.TryGetValue(key, out var list))
                    items[key] = list = [];
                list.AddRange(encodedValue.Split(',').Select(Decode));
            }
        }

        return pairs;
    }

    private static string Decode(string value) => Uri.UnescapeDataString(value.Replace('+', ' '));
}
