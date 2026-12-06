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

    private IReadOnlyDictionary<string, string>? _query;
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

    public IReadOnlyDictionary<string, string> Query => _query ??= ReadQuery();

    public string Route(string name) =>
        RouteValues.TryGetValue(name, out var value)
            ? value
            : throw new InvalidOperationException($"Route parameter '{name}' is not part of the matched route");

    public Guid RouteGuid(string name) =>
        Guid.TryParse(Route(name), out var value)
            ? value
            : throw new WebApiException($"Route parameter '{name}' is invalid");

    public string? Header(string name) => Gateway.GetHeader(name);

    public T BindQuery<T>() => QueryBinder.Bind<T>(Query);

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

    private IReadOnlyDictionary<string, string> ReadQuery()
    {
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (Gateway.QueryStringParameters != null)
        {
            foreach (var pair in Gateway.QueryStringParameters)
                query[pair.Key] = pair.Value;
        }
        else
        {
            return ParsePairs(Gateway.RawQueryString?.TrimStart('?'));
        }

        return query;
    }

    private static Dictionary<string, string> ParsePairs(string? encoded)
    {
        var pairs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var pair in (encoded ?? "").Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=');
            var key = Decode(separator < 0 ? pair : pair[..separator]);
            var value = separator < 0 ? "" : Decode(pair[(separator + 1)..]);

            pairs[key] = pairs.TryGetValue(key, out var existing) ? $"{existing},{value}" : value;
        }

        return pairs;
    }

    private static string Decode(string value) => Uri.UnescapeDataString(value.Replace('+', ' '));
}
