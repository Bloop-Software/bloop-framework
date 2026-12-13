using System.Text;

namespace Bloop.AWS.Lambda;

// API Gateway proxy event tolerant of both the v1 (REST) and v2 (HTTP API) payload
// shapes, since emulators do not always match the configured payload format version.
public class GatewayEvent
{
    private const string EmulatorPrefix = "execute-api";

    public string? Body { get; set; }

    public bool IsBase64Encoded { get; set; }

    public Dictionary<string, string>? Headers { get; set; }

    // HTTP API v2 moves the Cookie header here, one "name=value" per entry.
    public List<string>? Cookies { get; set; }

    public Dictionary<string, string>? PathParameters { get; set; }

    public Dictionary<string, string>? QueryStringParameters { get; set; }

    public string? RawQueryString { get; set; }

    public string? RawPath { get; set; }

    public string? Path { get; set; }

    public string? HttpMethod { get; set; }

    public string? RouteKey { get; set; }

    public GatewayRequestContext? RequestContext { get; set; }

    // Still percent-encoded. rawPath is preferred: it is the path exactly as the caller
    // sent it, which AWS's own adapters also treat as encoded.
    public string? ResolvedPath =>
        RawPath ?? Path ?? RequestContext?.Http?.Path;

    public string? ResolvedMethod =>
        RequestContext?.Http?.Method ?? HttpMethod;

    public string? ResolvedSourceIp =>
        RequestContext?.Http?.SourceIp ?? RequestContext?.Identity?.SourceIp;

    public string? ResolvedBody =>
        Body != null && IsBase64Encoded
            ? Encoding.UTF8.GetString(Convert.FromBase64String(Body))
            : Body;

    // The path as the application's routes see it. API Gateway prefixes the path with the
    // stage name for any stage other than $default, and emulators serve an API under
    // /execute-api/{apiId}/{stage}. Only those two known prefixes are removed; anything
    // else in front of a route is part of the path and will not match.
    //
    // The path arrives percent-encoded, as the caller sent it. Each segment is decoded
    // once, after splitting, so an encoded "/" stays inside its segment and an encoded
    // "%" is not decoded a second time.
    public string[] ResolveRouteSegments()
    {
        var segments = (ResolvedPath ?? "/").Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (segments.Length >= 3 && segments[0] == EmulatorPrefix)
            segments = segments[3..];
        else if (RequestContext?.Stage is { Length: > 0 } stage && stage != "$default"
                 && segments.Length > 0 && segments[0] == stage)
            segments = segments[1..];

        return Array.ConvertAll(segments, Uri.UnescapeDataString);
    }

    // HTTP API v2 lower-cases header names while v1 and emulators preserve the caller's casing.
    public string? GetHeader(string name)
    {
        if (Headers == null)
            return null;

        foreach (var header in Headers)
        {
            if (header.Key.Equals(name, StringComparison.OrdinalIgnoreCase))
                return header.Value;
        }

        return null;
    }

    // From v2's cookies, or else the Cookie header that v1 and emulators pass on. Of two
    // cookies with the same name the first is taken, which browsers send for the more
    // specific path.
    public string? GetCookie(string name)
    {
        var pairs = Cookies is { Count: > 0 } cookies
            ? cookies.SelectMany(c => c.Split(';'))
            : (GetHeader("Cookie") ?? "").Split(';');

        foreach (var pair in pairs)
        {
            var separator = pair.IndexOf('=');
            if (separator > 0 && pair[..separator].Trim() == name)
                return pair[(separator + 1)..].Trim();
        }

        return null;
    }
}

public class GatewayRequestContext
{
    public string? Stage { get; set; }

    public GatewayRequestIdentity? Identity { get; set; }

    public GatewayRequestHttp? Http { get; set; }
}

public class GatewayRequestIdentity
{
    public string? SourceIp { get; set; }
}

public class GatewayRequestHttp
{
    public string? Method { get; set; }

    public string? Path { get; set; }

    public string? SourceIp { get; set; }
}
