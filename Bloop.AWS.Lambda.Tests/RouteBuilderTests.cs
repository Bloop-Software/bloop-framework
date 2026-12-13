using Bloop.AWS.Lambda.Routing;
using Xunit;

namespace Bloop.AWS.Lambda.Tests;

public class RouteBuilderTests
{
    private static readonly Func<ApiRequest, Task<ApiResult>> Noop = _ => Task.FromResult(ApiResult.NoContent());

    private static RouteBuilder Routes() => new RouteBuilder()
        .Get("/tasks", Noop)
        .Post("/tasks", Noop)
        .Get("/tasks/{id}", Noop)
        .Get("/tasks/today", Noop)
        .Delete("/tasks/{id}", Noop)
        .Get("/projects/{projectId}/tasks", Noop);

    private static RouteMatch Match(string method, string path) =>
        Routes().Match(method, path.Split('/', StringSplitOptions.RemoveEmptyEntries));

    [Fact]
    public void Match_ExactLiteralPath_SelectsRouteForMethod()
    {
        var match = Match("POST", "/tasks");

        Assert.Equal("POST", match.Route!.Method);
        Assert.Equal("/tasks", match.Route.Template.Text);
    }

    [Fact]
    public void Match_ParameterSegment_IsCapturedWithoutDecodingAgain()
    {
        var match = Match("GET", "/tasks/50%25");

        Assert.Equal("/tasks/{id}", match.Route!.Template.Text);
        Assert.Equal("50%25", match.Values["id"]);
    }

    [Fact]
    public void Match_LiteralBeatsParameter()
    {
        Assert.Equal("/tasks/today", Match("GET", "/tasks/today").Route!.Template.Text);
    }

    [Fact]
    public void Match_NestedParameter_Captured()
    {
        var match = Match("GET", "/projects/42/tasks/");

        Assert.Equal("/projects/{projectId}/tasks", match.Route!.Template.Text);
        Assert.Equal("42", match.Values["projectId"]);
    }

    [Theory]
    [InlineData("/x/tasks/7")]
    [InlineData("/tasks/5/tasks/7")]
    [InlineData("/a/b/c/tasks")]
    public void Match_ExtraLeadingSegments_DoNotMatch(string path)
    {
        var match = Match("GET", path);

        Assert.Null(match.Route);
        Assert.False(match.PathMatched);
    }

    [Fact]
    public void Match_MethodIsCaseInsensitive()
    {
        Assert.NotNull(Match("get", "/tasks").Route);
    }

    [Fact]
    public void Match_KnownPathWrongMethod_ReportsPathMatched()
    {
        var match = Match("PUT", "/tasks");

        Assert.Null(match.Route);
        Assert.True(match.PathMatched);
    }

    [Fact]
    public void Match_UnknownPath_ReportsNotFound()
    {
        var match = Match("GET", "/nothing/here");

        Assert.Null(match.Route);
        Assert.False(match.PathMatched);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Match_LiteralsArePreferredByPosition_WhateverTheRegistrationOrder(bool reversed)
    {
        (string Template, string Method)[] templates =
        [
            ("/sites/{siteId}/members", "GET"),
            ("/sites/current/{memberId}", "GET"),
            ("/sites/{siteId}/{memberId}", "GET"),
        ];
        var routes = new RouteBuilder();
        foreach (var (template, method) in reversed ? templates.Reverse() : templates)
            routes.Map(method, template, Noop);

        Assert.Equal("/sites/current/{memberId}", routes.Match("GET", ["sites", "current", "members"]).Route!.Template.Text);
        Assert.Equal("/sites/{siteId}/members", routes.Match("GET", ["sites", "mine", "members"]).Route!.Template.Text);
        Assert.Equal("/sites/{siteId}/{memberId}", routes.Match("GET", ["sites", "mine", "theirs"]).Route!.Template.Text);
    }

    [Theory]
    [InlineData("GET", "/tasks/{id}")]
    [InlineData("get", "/tasks/{taskId}")]
    [InlineData("GET", "/Tasks/{other}/")]
    public void Map_SameMethodAndTemplateTwice_Throws(string method, string template)
    {
        var routes = new RouteBuilder().Get("/tasks/{id}", Noop);

        var ex = Assert.Throws<InvalidOperationException>(() => routes.Map(method, template, Noop));

        Assert.Contains("already mapped as 'GET /tasks/{id}'", ex.Message);
    }

    [Theory]
    [InlineData("GET", true)]
    [InlineData("HEAD", true)]
    [InlineData("POST", false)]
    [InlineData("PUT", false)]
    [InlineData("PATCH", false)]
    [InlineData("DELETE", false)]
    public void Map_OnlyGetAndHead_OnlyRead(string method, bool onlyReads)
    {
        var routes = new RouteBuilder().Map(method, "/tasks", Noop);

        Assert.Equal(onlyReads, routes.Match(method, ["tasks"]).Route!.OnlyReads);
    }

    [Fact]
    public void GetThatWrites_IsAGetThatDoesNotOnlyRead()
    {
        var routes = new RouteBuilder().GetThatWrites("/tasks/{id}/accept", Noop);

        var route = routes.Match("GET", ["tasks", "1", "accept"]).Route!;

        Assert.False(route.OnlyReads);
        Assert.Equal(["GET /tasks/{id}/accept"], routes.Keys);
        Assert.Throws<InvalidOperationException>(() => routes.Get("/tasks/{id}/accept", Noop));
    }

    [Fact]
    public void Map_SameTemplateForAnotherMethod_IsAllowed()
    {
        var routes = new RouteBuilder().Get("/tasks/{id}", Noop).Delete("/tasks/{id}", Noop);

        Assert.Equal("DELETE", routes.Match("DELETE", ["tasks", "7"]).Route!.Method);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/tasks/x{id}")]
    [InlineData("/tasks/{id}/sub/{id}")]
    public void Map_InvalidTemplate_Throws(string template)
    {
        Assert.Throws<ArgumentException>(() => new RouteBuilder().Get(template, Noop));
    }
}

public class GatewayEventTests
{
    private static string Route(GatewayEvent request) => "/" + string.Join('/', request.ResolveRouteSegments());

    [Fact]
    public void ResolveRouteSegments_DefaultStage_LeavesPathAlone()
    {
        var request = new GatewayEvent
        {
            RawPath = "/tasks/7",
            RequestContext = new GatewayRequestContext { Stage = "$default" },
        };

        Assert.Equal("/tasks/7", Route(request));
    }

    [Fact]
    public void ResolveRouteSegments_NamedStage_IsRemovedOnlyFromTheFront()
    {
        var request = new GatewayEvent
        {
            RawPath = "/prod/tasks/prod",
            RequestContext = new GatewayRequestContext { Stage = "prod" },
        };

        Assert.Equal("/tasks/prod", Route(request));
    }

    [Fact]
    public void ResolveRouteSegments_EmulatorPrefix_IsRemoved()
    {
        var request = new GatewayEvent { RawPath = "/execute-api/033b4c49a6/$default/tasks/7" };

        Assert.Equal("/tasks/7", Route(request));
    }

    [Fact]
    public void ResolveRouteSegments_DecodesEachSegmentOnce_AfterSplitting()
    {
        var request = new GatewayEvent
        {
            RawPath = "/prod/notes/hello%20world/a%2Fb/50%2525",
            RequestContext = new GatewayRequestContext { Stage = "prod" },
        };

        Assert.Equal(["notes", "hello world", "a/b", "50%25"], request.ResolveRouteSegments());
    }

    [Fact]
    public void ResolveRouteSegments_UnknownPrefix_IsKept()
    {
        var request = new GatewayEvent { RawPath = "/anything/tasks/7" };

        Assert.Equal("/anything/tasks/7", Route(request));
    }

    [Fact]
    public void GetHeader_IgnoresCase()
    {
        var request = new GatewayEvent { Headers = new() { ["user-agent"] = "x" } };

        Assert.Equal("x", request.GetHeader("User-Agent"));
        Assert.Null(request.GetHeader("Authorization"));
    }
}
