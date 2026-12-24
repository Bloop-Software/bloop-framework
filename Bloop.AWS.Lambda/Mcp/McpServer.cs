using Bloop.AWS.Lambda.Routing;
using Bloop.WebApi;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Bloop.AWS.Lambda.Mcp;

// A Model Context Protocol server that offers tools over Streamable HTTP and keeps
// nothing between requests, which is what a Lambda function can be. It answers every
// request with one JSON object, never a stream.
//
// Two generations of client are served from the one address. A request that carries its
// protocol version in _meta is answered as the 2026-07-28 revision asks: no handshake,
// server/discover, and headers that repeat the method and the tool's name. Anything
// else is answered as the revisions before it ask, which open with initialize.
public sealed class McpServer<TContext>
{
    public const string ProtocolVersionHeader = "MCP-Protocol-Version";
    public const string MethodHeader = "Mcp-Method";
    public const string NameHeader = "Mcp-Name";

    public const string ProtocolVersionKey = "io.modelcontextprotocol/protocolVersion";
    public const string ClientCapabilitiesKey = "io.modelcontextprotocol/clientCapabilities";
    public const string ServerInfoKey = "io.modelcontextprotocol/serverInfo";

    public const int ParseError = -32700;
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;
    public const int HeaderMismatch = -32020;
    public const int UnsupportedProtocolVersion = -32022;

    // Newest first: an older client that asks for a version not listed is offered the first.
    public static readonly IReadOnlyList<string> StatelessVersions = ["2026-07-28"];
    public static readonly IReadOnlyList<string> HandshakeVersions = ["2025-11-25", "2025-06-18", "2025-03-26"];

    private const string Base64Start = "=?base64?";
    private const string Base64End = "?=";

    // How long a client may keep what it was told: the server's description for an hour,
    // and the tools, which depend on who asks, for five minutes.
    private const int DescriptionFreshMs = 3_600_000;
    private const int ToolsFreshMs = 300_000;

    private readonly McpServerInfo _info;
    private readonly HashSet<string> _origins;

    public McpServer(McpServerInfo info, IReadOnlyList<McpTool<TContext>> tools, IReadOnlyList<string>? allowedOrigins = null)
    {
        var twice = tools.GroupBy(tool => tool.Name).FirstOrDefault(named => named.Count() > 1);
        if (twice != null)
            throw new ArgumentException($"The tool '{twice.Key}' is listed twice", nameof(tools));

        _info = info;
        Tools = tools;
        _origins = new HashSet<string>(allowedOrigins ?? [], StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<McpTool<TContext>> Tools { get; }

    // Open says who is calling and refuses anyone who may not: it runs before the request
    // is read, so a caller who is refused learns nothing from what they sent.
    public async Task<ApiResult> AnswerAsync(ApiRequest request, Func<ApiRequest, Task<TContext>> open)
    {
        // A page in a browser sends its origin, and no page is expected here unless it was named.
        if (request.Header("Origin") is { Length: > 0 } origin && !_origins.Contains(origin))
            return Error(HttpStatusCode.Forbidden, null, InvalidRequest, "Requests from this origin are not taken");

        var context = await open(request);

        JsonNode? read;
        try
        {
            read = JsonNode.Parse(request.Gateway.ResolvedBody ?? "");
        }
        catch (JsonException)
        {
            return Error(HttpStatusCode.BadRequest, null, ParseError, "The body is not JSON");
        }

        if (read is not JsonObject message)
            return Error(HttpStatusCode.BadRequest, null, InvalidRequest, "The body is one JSON-RPC request or notification");

        var method = Text(message["method"]);
        if (method == null)
        {
            return message.ContainsKey("result") || message.ContainsKey("error")
                ? Accepted()
                : Error(HttpStatusCode.BadRequest, null, InvalidRequest, "The request names no method");
        }

        if (!message.TryGetPropertyValue("id", out var id))
            return Accepted();

        if (id?.GetValueKind() is not (JsonValueKind.String or JsonValueKind.Number))
            return Error(HttpStatusCode.BadRequest, null, InvalidRequest, "A request's id is text or a number");

        var parameters = message["params"] as JsonObject;
        var meta = parameters?["_meta"] as JsonObject;
        var header = request.Header(ProtocolVersionHeader)?.Trim();

        return meta?.ContainsKey(ProtocolVersionKey) == true || (header != null && StatelessVersions.Contains(header))
            ? await StatelessAsync(request, context, id, method, parameters, meta, header)
            : await HandshakeAsync(request, context, id, method, parameters, header);
    }

    private async Task<ApiResult> StatelessAsync(
        ApiRequest request, TContext context, JsonNode id, string method, JsonObject? parameters, JsonObject? meta, string? header)
    {
        var version = Text(meta?[ProtocolVersionKey]);
        if (version == null)
            return Error(HttpStatusCode.BadRequest, id, InvalidParams, $"The request needs _meta[\"{ProtocolVersionKey}\"]");

        if (Differs(request, ProtocolVersionHeader, version) is { } versionDiffers)
            return Error(HttpStatusCode.BadRequest, id, HeaderMismatch, versionDiffers);

        if (!StatelessVersions.Contains(version))
            return Unsupported(id, UnsupportedProtocolVersion, version);

        if (meta?[ClientCapabilitiesKey] is not JsonObject)
            return Error(HttpStatusCode.BadRequest, id, InvalidParams, $"The request needs _meta[\"{ClientCapabilitiesKey}\"]");

        if (Differs(request, MethodHeader, method) is { } methodDiffers)
            return Error(HttpStatusCode.BadRequest, id, HeaderMismatch, methodDiffers);

        switch (method)
        {
            case "server/discover":
                return Result(id, Stamped(Instructed(new JsonObject
                {
                    ["supportedVersions"] = Words([.. StatelessVersions, .. HandshakeVersions]),
                    ["capabilities"] = Capabilities(),
                    ["ttlMs"] = DescriptionFreshMs,
                    ["cacheScope"] = "public",
                })));

            case "tools/list":
                // Private: which tools are listed depends on what the caller may do.
                return Result(id, Stamped(new JsonObject
                {
                    ["tools"] = Listed(context),
                    ["ttlMs"] = ToolsFreshMs,
                    ["cacheScope"] = "private",
                }));

            case "tools/call":
                if (Text(parameters?["name"]) is { } name && Differs(request, NameHeader, name) is { } nameDiffers)
                    return Error(HttpStatusCode.BadRequest, id, HeaderMismatch, nameDiffers);

                return await CallAsync(context, id, parameters, Stamped, request.CancellationToken);

            default:
                return Error(HttpStatusCode.NotFound, id, MethodNotFound, $"Method not found: {method}");
        }
    }

    private async Task<ApiResult> HandshakeAsync(
        ApiRequest request, TContext context, JsonNode id, string method, JsonObject? parameters, string? header)
    {
        if (header != null && !HandshakeVersions.Contains(header))
            return Unsupported(id, InvalidParams, header);

        switch (method)
        {
            case "initialize":
                var asked = Text(parameters?["protocolVersion"]);
                return Result(id, Instructed(new JsonObject
                {
                    ["protocolVersion"] = asked != null && HandshakeVersions.Contains(asked) ? asked : HandshakeVersions[0],
                    ["capabilities"] = Capabilities(),
                    ["serverInfo"] = Identity(),
                }));

            case "ping":
                return Result(id, new JsonObject());

            case "tools/list":
                return Result(id, new JsonObject { ["tools"] = Listed(context) });

            case "tools/call":
                return await CallAsync(context, id, parameters, result => result, request.CancellationToken);

            default:
                return Error(HttpStatusCode.OK, id, MethodNotFound, $"Method not found: {method}");
        }
    }

    private async Task<ApiResult> CallAsync(
        TContext context, JsonNode id, JsonObject? parameters, Func<JsonObject, JsonObject> finish,
        CancellationToken cancellationToken)
    {
        var name = Text(parameters?["name"]);
        var tool = Tools.FirstOrDefault(t => t.Name == name);
        if (tool == null)
            return Error(HttpStatusCode.OK, id, InvalidParams, $"Unknown tool: {name}");

        JsonObject arguments;
        switch (parameters?["arguments"])
        {
            case null: arguments = new JsonObject(); break;
            case JsonObject given: arguments = given; break;
            default: return Error(HttpStatusCode.OK, id, InvalidParams, "A tool's arguments are an object");
        }

        var missing = (tool.Input["required"] as JsonArray ?? new JsonArray())
            .Select(Text)
            .FirstOrDefault(required => required != null && arguments[required] == null);
        if (missing != null)
            return Result(id, finish(Failed($"{missing} is required")));

        try
        {
            var answer = await tool.Run(context, arguments.Deserialize<JsonElement>(), cancellationToken);
            var said = JsonSerializer.SerializeToNode(answer, answer.GetType(), GatewayResponses.JsonOptions);

            var result = new JsonObject
            {
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = said?.ToJsonString() ?? "null" }),
                ["isError"] = false,
            };
            if (said is JsonObject structured)
                result["structuredContent"] = structured;

            return Result(id, finish(result));
        }
        catch (WebApiException refused) when ((int)refused.StatusCode is >= 400 and < 500)
        {
            return Result(id, finish(Failed($"{refused.Message} ({refused.Code})")));
        }
    }

    private static JsonObject Failed(string why) =>
        new()
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = why }),
            ["isError"] = true,
        };

    private JsonArray Listed(TContext context) =>
        [.. Tools.Where(tool => tool.Offered?.Invoke(context) != false).Select(tool => (JsonNode)new JsonObject
        {
            ["name"] = tool.Name,
            ["title"] = tool.Title,
            ["description"] = tool.Description,
            ["inputSchema"] = tool.Input.DeepClone(),
            ["annotations"] = new JsonObject
            {
                ["title"] = tool.Title,
                ["readOnlyHint"] = tool.ReadOnly,
                ["destructiveHint"] = false,
                ["idempotentHint"] = tool.ReadOnly || tool.Idempotent,
                ["openWorldHint"] = false,
            },
        })];

    private static JsonObject Capabilities() => new() { ["tools"] = new JsonObject() };

    private JsonObject Identity() =>
        new() { ["name"] = _info.Name, ["title"] = _info.Title, ["version"] = _info.Version };

    private JsonObject Instructed(JsonObject result)
    {
        if (_info.Instructions != null)
            result["instructions"] = _info.Instructions;

        return result;
    }

    // What every result of the 2026-07-28 revision carries besides its own fields.
    private JsonObject Stamped(JsonObject result)
    {
        result["resultType"] = "complete";
        result["_meta"] = new JsonObject { [ServerInfoKey] = Identity() };
        return result;
    }

    // Null when the header says what the body says. A value that is not plain ASCII
    // arrives as base64 between markers.
    private static string? Differs(ApiRequest request, string header, string body)
    {
        var sent = request.Header(header)?.Trim();
        if (sent == null)
            return $"Header mismatch: the {header} header is missing";

        if (sent.StartsWith(Base64Start, StringComparison.Ordinal) && sent.EndsWith(Base64End, StringComparison.Ordinal))
        {
            try
            {
                sent = Encoding.UTF8.GetString(Convert.FromBase64String(sent[Base64Start.Length..^Base64End.Length]));
            }
            catch (FormatException)
            {
                return $"Header mismatch: the {header} header is not valid base64";
            }
        }

        return sent == body ? null : $"Header mismatch: {header} header value '{sent}' does not match body value '{body}'";
    }

    private static ApiResult Unsupported(JsonNode id, int code, string requested) =>
        Error(HttpStatusCode.BadRequest, id, code, "Unsupported protocol version", new JsonObject
        {
            ["supported"] = Words([.. StatelessVersions, .. HandshakeVersions]),
            ["requested"] = requested,
        });

    private static JsonArray Words(IEnumerable<string> words) => new([.. words.Select(word => JsonValue.Create(word))]);

    private static string? Text(JsonNode? node) =>
        node?.GetValueKind() == JsonValueKind.String ? node.GetValue<string>() : null;

    private static ApiResult Accepted() => ApiResult.Accepted();

    private static ApiResult Result(JsonNode id, JsonObject result) =>
        Envelope(HttpStatusCode.OK, new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result });

    private static ApiResult Error(HttpStatusCode status, JsonNode? id, int code, string message, JsonObject? data = null)
    {
        var error = new JsonObject { ["code"] = code, ["message"] = message };
        if (data != null)
            error["data"] = data;

        return Envelope(status, new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = error });
    }

    private static ApiResult Envelope(HttpStatusCode status, JsonObject envelope) =>
        ApiResult.Content(status, GatewayResponses.JsonContentType, envelope.ToJsonString());
}
