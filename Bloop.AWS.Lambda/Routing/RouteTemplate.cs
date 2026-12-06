namespace Bloop.AWS.Lambda.Routing;

internal sealed class RouteTemplate
{
    private readonly (string Value, bool IsParameter)[] _segments;

    private RouteTemplate(string text, (string Value, bool IsParameter)[] segments)
    {
        Text = text;
        _segments = segments;
        LiteralCount = segments.Count(s => !s.IsParameter);
    }

    public string Text { get; }

    public int LiteralCount { get; }

    public static RouteTemplate Parse(string template)
    {
        var parts = template.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var segments = new (string, bool)[parts.Length];
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            var isParameter = part.Length > 2 && part[0] == '{' && part[^1] == '}';

            if (!isParameter && (part.Contains('{') || part.Contains('}')))
                throw new ArgumentException(
                    $"Route '{template}': a parameter must span a whole segment", nameof(template));

            var value = isParameter ? part[1..^1] : part;
            if (isParameter && !names.Add(value))
                throw new ArgumentException(
                    $"Route '{template}': duplicate parameter '{value}'", nameof(template));

            segments[i] = (value, isParameter);
        }

        if (segments.Length == 0)
            throw new ArgumentException($"Route '{template}' has no segments", nameof(template));

        return new RouteTemplate(template, segments);
    }

    // Segments arrive decoded exactly once by GatewayEvent.ResolveRouteSegments, so they
    // are compared and captured as they are. Decoding again here would turn an encoded
    // "%252e" into "." behind the back of anything that inspected the path.
    public bool TryMatch(string[] pathSegments, out Dictionary<string, string>? values)
    {
        values = null;

        if (pathSegments.Length != _segments.Length)
            return false;

        for (var i = 0; i < _segments.Length; i++)
        {
            var (value, isParameter) = _segments[i];

            if (!isParameter && !value.Equals(pathSegments[i], StringComparison.OrdinalIgnoreCase))
                return false;
        }

        values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < _segments.Length; i++)
        {
            if (_segments[i].IsParameter)
                values[_segments[i].Value] = pathSegments[i];
        }

        return true;
    }
}
