using Amazon.Lambda.APIGatewayEvents;
using Bloop.AWS.Lambda.Mcp;
using Bloop.AWS.Lambda.Routing;
using Bloop.WebApi;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Bloop.AWS.Lambda.Tests;

public class McpServerTests
{
    private const string Stateless = "2026-07-28";

    private sealed record Caller(bool Admin);

    private static readonly McpTool<Caller>[] Tools =
    [
        new("echo", "Echo", "Says it back.",
            McpSchema.Object(["text"], ("text", McpSchema.Text("What to say.")), ("times", McpSchema.Integer("How often.", 1, 5))),
            (_, arguments, _) => Task.FromResult<object>(new { Said = arguments.GetProperty("text").GetString() }))
        { ReadOnly = true },
        new("names", "Names", "Lists names.", McpSchema.Object([]),
            (_, _, _) => Task.FromResult<object>(new[] { "a", "b" }))
        { ReadOnly = true },
        new("refuse", "Refuse", "Always refuses.", McpSchema.Object([]),
            (_, _, _) => throw new WebApiException(HttpStatusCode.Forbidden, "not_yours", "That is not yours")),
        new("fault", "Fault", "Always breaks.", McpSchema.Object([]),
            (_, _, _) => throw new InvalidOperationException("broken")),
        new("secret", "Secret", "For administrators.", McpSchema.Object([]),
            (_, _, _) => Task.FromResult<object>(new { Ok = true }))
        { Offered = caller => caller.Admin, Idempotent = true },
    ];

    private sealed class ToolsHandler : RoutedHandler
    {
        protected override void MapRoutes(RouteBuilder routes) => routes.MapMcp(
            "/mcp",
            new McpServer<Caller>(
                new McpServerInfo("tools", "Tools", "1.2.3", "Use echo."), Tools, ["https://inspector.example"]),
            request => request.Header("x-key") is { } key
                ? Task.FromResult(new Caller(key == "admin"))
                : throw new WebApiException(HttpStatusCode.Unauthorized, "Authentication required"));
    }

    private static async Task<APIGatewayHttpApiV2ProxyResponse> Send(
        string body, Dictionary<string, string>? headers = null, string method = "POST", string? key = "member")
    {
        var sent = new Dictionary<string, string>(headers ?? []);
        if (key != null)
            sent["x-key"] = key;

        return await new ToolsHandler().Handle(RoutedHandlerTests.Event(method, "/mcp", body, headers: sent), new TestLambdaContext());
    }

    private static string Request(string method, object? parameters = null, object? id = null) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id ?? 7,
            ["method"] = method,
            ["params"] = parameters,
        }.Where(field => field.Value != null).ToDictionary());

    // A request as a client of the 2026-07-28 revision sends it: its version in _meta,
    // and the method, and a tool's name, repeated in headers.
    private static Task<APIGatewayHttpApiV2ProxyResponse> SendStateless(
        string method, JsonObject? parameters = null, Action<Dictionary<string, string>>? headers = null,
        Action<JsonObject>? meta = null, string? key = "member")
    {
        var stated = new JsonObject
        {
            [McpServer<Caller>.ProtocolVersionKey] = Stateless,
            [McpServer<Caller>.ClientCapabilitiesKey] = new JsonObject(),
        };
        meta?.Invoke(stated);

        parameters ??= [];
        parameters["_meta"] = stated;

        var sent = new Dictionary<string, string>
        {
            ["mcp-protocol-version"] = Stateless,
            ["mcp-method"] = method,
        };
        if (parameters["name"] is { } name)
            sent["mcp-name"] = name.GetValue<string>();
        headers?.Invoke(sent);

        return Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = "a", ["method"] = method, ["params"] = parameters }.ToJsonString(), sent, key: key);
    }

    private static JsonElement Json(APIGatewayHttpApiV2ProxyResponse response) => JsonDocument.Parse(response.Body).RootElement;

    private static JsonElement Result(APIGatewayHttpApiV2ProxyResponse response)
    {
        Assert.True(response.StatusCode == 200, $"Answered {response.StatusCode}: {response.Body}");
        Assert.Equal("application/json", response.Headers["Content-Type"]);
        return Json(response).GetProperty("result");
    }

    private static void AssertError(APIGatewayHttpApiV2ProxyResponse response, int status, int code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(code, Json(response).GetProperty("error").GetProperty("code").GetInt32());
    }

    private static IEnumerable<string?> Names(JsonElement result) =>
        result.GetProperty("tools").EnumerateArray().Select(tool => tool.GetProperty("name").GetString());

    [Theory]
    [InlineData("2025-06-18", "2025-06-18")]
    [InlineData("2025-03-26", "2025-03-26")]
    [InlineData("1999-01-01", "2025-11-25")]
    public async Task Initialize_AgreesToTheVersionAsked_OrOffersTheNewestOfItsOwn(string asked, string agreed)
    {
        var response = await Send(Request("initialize", new { protocolVersion = asked, capabilities = new { }, clientInfo = new { name = "c", version = "1" } }));

        var result = Result(response);
        Assert.Equal(7, Json(response).GetProperty("id").GetInt32());
        Assert.Equal(agreed, result.GetProperty("protocolVersion").GetString());
        Assert.Equal(JsonValueKind.Object, result.GetProperty("capabilities").GetProperty("tools").ValueKind);
        Assert.Equal("tools", result.GetProperty("serverInfo").GetProperty("name").GetString());
        Assert.Equal("Tools", result.GetProperty("serverInfo").GetProperty("title").GetString());
        Assert.Equal("1.2.3", result.GetProperty("serverInfo").GetProperty("version").GetString());
        Assert.Equal("Use echo.", result.GetProperty("instructions").GetString());
        Assert.False(result.TryGetProperty("resultType", out _));
    }

    [Theory]
    [InlineData("""{"jsonrpc":"2.0","method":"notifications/initialized"}""")]
    [InlineData("""{"jsonrpc":"2.0","id":3,"result":{}}""")]
    public async Task ANotification_OrAnAnswer_IsTakenInWithNothingSaid(string body)
    {
        var response = await Send(body);

        Assert.Equal(202, response.StatusCode);
        Assert.Null(response.Body);
    }

    [Fact]
    public async Task Ping_IsAnsweredEmpty_WithTheIdAsSent()
    {
        var response = await Send(Request("ping", id: "p-1"));

        Assert.Empty(Result(response).EnumerateObject());
        Assert.Equal("p-1", Json(response).GetProperty("id").GetString());
    }

    [Fact]
    public async Task TheList_HasWhatTheCallerIsOffered_AndSaysHowEachToolBehaves()
    {
        var member = Result(await Send(Request("tools/list")));
        var admin = Result(await Send(Request("tools/list"), key: "admin"));

        Assert.Equal(["echo", "names", "refuse", "fault"], Names(member));
        Assert.Equal(["echo", "names", "refuse", "fault", "secret"], Names(admin));

        var echo = member.GetProperty("tools")[0];
        Assert.Equal("Echo", echo.GetProperty("title").GetString());
        Assert.Equal("Says it back.", echo.GetProperty("description").GetString());
        Assert.Equal("object", echo.GetProperty("inputSchema").GetProperty("type").GetString());
        Assert.Equal("text", echo.GetProperty("inputSchema").GetProperty("required")[0].GetString());
        Assert.False(echo.GetProperty("inputSchema").GetProperty("additionalProperties").GetBoolean());
        Assert.True(echo.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
        Assert.False(member.GetProperty("tools")[2].GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
        Assert.False(member.GetProperty("tools")[2].GetProperty("annotations").GetProperty("destructiveHint").GetBoolean());
        Assert.True(admin.GetProperty("tools")[4].GetProperty("annotations").GetProperty("idempotentHint").GetBoolean());
    }

    [Fact]
    public async Task ACall_GivesTheAnswerAsTextAndAsAnObject()
    {
        var result = Result(await Send(Request("tools/call", new { name = "echo", arguments = new { text = "hello" } })));

        Assert.False(result.GetProperty("isError").GetBoolean());
        Assert.Equal("hello", result.GetProperty("structuredContent").GetProperty("said").GetString());
        var content = Assert.Single(result.GetProperty("content").EnumerateArray());
        Assert.Equal("text", content.GetProperty("type").GetString());
        Assert.Equal("""{"said":"hello"}""", content.GetProperty("text").GetString());
    }

    [Fact]
    public async Task AnAnswerThatIsAList_IsGivenAsTextOnly()
    {
        var result = Result(await Send(Request("tools/call", new { name = "names" })));

        Assert.Equal("""["a","b"]""", result.GetProperty("content")[0].GetProperty("text").GetString());
        Assert.False(result.TryGetProperty("structuredContent", out _));
    }

    [Theory]
    [InlineData("""{"name":"echo","arguments":{}}""", "text is required")]
    [InlineData("""{"name":"echo","arguments":{"text":null}}""", "text is required")]
    [InlineData("""{"name":"refuse"}""", "That is not yours (not_yours)")]
    public async Task WhatTheCallerGotWrong_IsTheToolsOwnFailure_NotTheProtocols(string parameters, string says)
    {
        var result = Result(await Send($$"""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{{parameters}}}"""));

        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Equal(says, result.GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Theory]
    [InlineData("""{"name":"nothing"}""")]
    [InlineData("""{"arguments":{}}""")]
    [InlineData("""{"name":"echo","arguments":"hello"}""")]
    public async Task ACallThatIsNotOne_IsRefusedAsInvalid(string parameters) =>
        AssertError(
            await Send($$"""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{{parameters}}}"""),
            200, McpServer<Caller>.InvalidParams);

    [Fact]
    public async Task AToolThatBreaks_IsTheServersFault() =>
        Assert.Equal(500, (await Send(Request("tools/call", new { name = "fault" }))).StatusCode);

    [Fact]
    public async Task AMethodItDoesNotHave_IsNotFound_AsEachGenerationExpects()
    {
        AssertError(await Send(Request("resources/list")), 200, McpServer<Caller>.MethodNotFound);
        AssertError(await SendStateless("resources/list"), 404, McpServer<Caller>.MethodNotFound);
    }

    [Fact]
    public async Task AnOlderClient_NamingAVersionItDoesNotKnow_IsToldWhichItDoes()
    {
        var response = await Send(Request("tools/list"), new() { ["mcp-protocol-version"] = "2024-11-05" });

        AssertError(response, 400, McpServer<Caller>.InvalidParams);
        var data = Json(response).GetProperty("error").GetProperty("data");
        Assert.Equal("2024-11-05", data.GetProperty("requested").GetString());
        Assert.Contains("2025-11-25", data.GetProperty("supported").EnumerateArray().Select(v => v.GetString()));
    }

    [Fact]
    public async Task AnOlderClient_NamingAVersionItKnows_IsServed() =>
        Assert.Equal(5, Names(Result(await Send(Request("tools/list"), new() { ["MCP-Protocol-Version"] = "2025-06-18" }, key: "admin"))).Count());

    [Fact]
    public async Task Discover_SaysWhatTheServerIsAndSpeaks_WithNoHandshake()
    {
        var result = Result(await SendStateless("server/discover"));

        Assert.Equal("complete", result.GetProperty("resultType").GetString());
        Assert.Equal(
            ["2026-07-28", "2025-11-25", "2025-06-18", "2025-03-26"],
            result.GetProperty("supportedVersions").EnumerateArray().Select(v => v.GetString()));
        Assert.Equal(JsonValueKind.Object, result.GetProperty("capabilities").GetProperty("tools").ValueKind);
        Assert.Equal("Use echo.", result.GetProperty("instructions").GetString());
        Assert.Equal("public", result.GetProperty("cacheScope").GetString());
        Assert.True(result.GetProperty("ttlMs").GetInt32() > 0);
        Assert.Equal("tools", result.GetProperty("_meta").GetProperty(McpServer<Caller>.ServerInfoKey).GetProperty("name").GetString());
    }

    [Fact]
    public async Task WithoutAHandshake_TheListIsForThisCallerOnly_AndACallIsComplete()
    {
        var list = Result(await SendStateless("tools/list"));
        Assert.Equal("complete", list.GetProperty("resultType").GetString());
        Assert.Equal("private", list.GetProperty("cacheScope").GetString());
        Assert.True(list.GetProperty("ttlMs").GetInt32() > 0);
        Assert.DoesNotContain("secret", Names(list));
        Assert.Contains("secret", Names(Result(await SendStateless("tools/list", key: "admin"))));

        var call = Result(await SendStateless(
            "tools/call", new JsonObject { ["name"] = "echo", ["arguments"] = new JsonObject { ["text"] = "hi" } }));
        Assert.Equal("complete", call.GetProperty("resultType").GetString());
        Assert.Equal("hi", call.GetProperty("structuredContent").GetProperty("said").GetString());
        Assert.Equal("1.2.3", call.GetProperty("_meta").GetProperty(McpServer<Caller>.ServerInfoKey).GetProperty("version").GetString());

        var refused = Result(await SendStateless("tools/call", new JsonObject { ["name"] = "refuse" }));
        Assert.True(refused.GetProperty("isError").GetBoolean());
        Assert.Equal("complete", refused.GetProperty("resultType").GetString());
    }

    [Fact]
    public async Task AHeaderThatDoesNotSayWhatTheBodySays_IsRefused()
    {
        var call = new JsonObject { ["name"] = "echo", ["arguments"] = new JsonObject { ["text"] = "hi" } };

        AssertError(await SendStateless("tools/list", headers: h => h.Remove("mcp-protocol-version")), 400, McpServer<Caller>.HeaderMismatch);
        AssertError(await SendStateless("tools/list", headers: h => h["mcp-protocol-version"] = "2025-11-25"), 400, McpServer<Caller>.HeaderMismatch);
        AssertError(await SendStateless("tools/list", headers: h => h.Remove("mcp-method")), 400, McpServer<Caller>.HeaderMismatch);
        AssertError(await SendStateless("tools/list", headers: h => h["mcp-method"] = "tools/call"), 400, McpServer<Caller>.HeaderMismatch);
        AssertError(await SendStateless("tools/call", (JsonObject)call.DeepClone(), h => h.Remove("mcp-name")), 400, McpServer<Caller>.HeaderMismatch);
        AssertError(await SendStateless("tools/call", (JsonObject)call.DeepClone(), h => h["mcp-name"] = "names"), 400, McpServer<Caller>.HeaderMismatch);
        AssertError(await SendStateless("tools/call", (JsonObject)call.DeepClone(), h => h["mcp-name"] = "=?base64?!!?="), 400, McpServer<Caller>.HeaderMismatch);

        var encoded = $"=?base64?{Convert.ToBase64String(Encoding.UTF8.GetBytes("echo"))}?=";
        Assert.False(Result(await SendStateless("tools/call", (JsonObject)call.DeepClone(), h => h["mcp-name"] = encoded))
            .GetProperty("isError").GetBoolean());
    }

    [Fact]
    public async Task AVersionItDoesNotSpeak_IsRefusedInAWayANewerClientRecognises()
    {
        var response = await SendStateless(
            "tools/list",
            headers: h => h["mcp-protocol-version"] = "2027-01-01",
            meta: m => m[McpServer<Caller>.ProtocolVersionKey] = "2027-01-01");

        AssertError(response, 400, McpServer<Caller>.UnsupportedProtocolVersion);
        var data = Json(response).GetProperty("error").GetProperty("data");
        Assert.Equal("2027-01-01", data.GetProperty("requested").GetString());
        Assert.Equal("2026-07-28", data.GetProperty("supported")[0].GetString());
    }

    [Fact]
    public async Task ARequestWithoutWhatEveryRequestCarries_IsInvalid()
    {
        AssertError(
            await SendStateless("tools/list", meta: m => m.Remove(McpServer<Caller>.ClientCapabilitiesKey)),
            400, McpServer<Caller>.InvalidParams);
        AssertError(
            await Send(Request("tools/list"), new() { ["mcp-protocol-version"] = Stateless, ["mcp-method"] = "tools/list" }),
            400, McpServer<Caller>.InvalidParams);
    }

    [Theory]
    [InlineData("not json", McpServer<Caller>.ParseError)]
    [InlineData("", McpServer<Caller>.ParseError)]
    [InlineData("""[{"jsonrpc":"2.0","id":1,"method":"ping"}]""", McpServer<Caller>.InvalidRequest)]
    [InlineData("""{"jsonrpc":"2.0","id":1}""", McpServer<Caller>.InvalidRequest)]
    [InlineData("""{"jsonrpc":"2.0","id":null,"method":"ping"}""", McpServer<Caller>.InvalidRequest)]
    public async Task ABodyThatIsNotOneRequest_IsRefused(string body, int code) =>
        AssertError(await Send(body), 400, code);

    [Theory]
    [InlineData("POST")]
    [InlineData("GET")]
    [InlineData("DELETE")]
    public async Task NobodyIsAnsweredBeforeTheyAreLetIn(string method) =>
        Assert.Equal(401, (await Send("not json", method: method, key: null)).StatusCode);

    [Theory]
    [InlineData("GET")]
    [InlineData("DELETE")]
    public async Task ThereIsNoStreamAndNoSession(string method) =>
        Assert.Equal(405, (await Send("", method: method)).StatusCode);

    [Fact]
    public async Task APageInABrowser_IsRefusedUnlessItsOriginWasNamed()
    {
        Assert.Equal(403, (await Send(Request("ping"), new() { ["origin"] = "https://elsewhere.example" })).StatusCode);
        Assert.Equal(403, (await Send(Request("ping"), new() { ["origin"] = "https://elsewhere.example" }, key: null)).StatusCode);
        Assert.Equal(200, (await Send(Request("ping"), new() { ["origin"] = "https://inspector.example" })).StatusCode);
    }

    [Fact]
    public void AToolListedTwice_IsRefusedAsTheServerIsMade() =>
        Assert.Throws<ArgumentException>(() => new McpServer<Caller>(new McpServerInfo("t", "T", "1"), [Tools[0], Tools[0]]));

    [Fact]
    public void ANullableShape_TakesNullBesideItsOwnKind()
    {
        var shape = McpSchema.Text("A word.", ["a", "b"]).OrNull();

        Assert.Equal("""["string","null"]""", shape["type"]!.ToJsonString());
        Assert.Equal("""["a","b",null]""", shape["enum"]!.ToJsonString());
    }
}
