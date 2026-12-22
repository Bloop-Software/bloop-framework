using Bloop.Client.Testing;
using Microsoft.Extensions.Time.Testing;
using System.Net;
using System.Text;
using Xunit;

namespace Bloop.Client.Tests;

public class AppStoreSourceTests
{
    private const string Page = "https://apps.apple.com/za/app/example/id1?uo=4";

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 22, 9, 0, 0, TimeSpan.Zero));
    private readonly RecordingLinks _links = new();
    private string _listing = """{"resultCount":0,"results":[]}""";
    private HttpStatusCode _status = HttpStatusCode.OK;
    private RecordingHandler? _handler;

    private sealed class RecordingLinks : ILinkOpener
    {
        public List<Uri> Opened { get; } = [];

        public Task<bool> OpenAsync(Uri address)
        {
            Opened.Add(address);
            return Task.FromResult(true);
        }
    }

    private AppStoreSource Source(string running = "1.4", string? country = "ZA")
    {
        _handler = new RecordingHandler(_ => new HttpResponseMessage(_status)
        {
            Content = new StringContent(_listing, Encoding.UTF8, "text/javascript"),
        });
        return new AppStoreSource(
            new HttpClient(_handler), new AppBuild(AppPlatforms.Ios, running), "app.example", _clock, _links, country);
    }

    private void List(string version, string released = "2026-12-01T10:00:00Z", string bundleId = "app.example", string page = Page) =>
        _listing = $$"""
            {"resultCount":1,"results":[{"bundleId":"{{bundleId}}","version":"{{version}}","trackViewUrl":"{{page}}",
            "currentVersionReleaseDate":"{{released}}"}]}
            """;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ANewerVersionInTheStore_IsFound_WithThePageItIsGotFrom()
    {
        List("1.5");
        var source = Source();

        var update = await source.CheckAsync(Cancel);

        Assert.Equal(new AppUpdate("1.5", Address: new Uri(Page)), update);
        Assert.Equal(
            "https://itunes.apple.com/lookup?bundleId=app.example&country=za", Assert.Single(_handler!.Requests).Uri.AbsoluteUri);

        await source.ApplyAsync(update!, Cancel);
        Assert.Equal([new Uri(Page)], _links.Opened);
    }

    [Theory]
    [InlineData("1.4")]
    [InlineData("1.4.0")]
    [InlineData("1.3.9")]
    [InlineData("soon")]
    public async Task TheSameVersion_OrAnOlderOne_OrOneThatCannotBeRead_IsNoNews(string listed)
    {
        List(listed);

        Assert.Null(await Source().CheckAsync(Cancel));
    }

    [Fact]
    public async Task AVersionListedWithinTheDay_IsNotSaidUntilEveryDeviceCanGetIt()
    {
        List("1.5", released: "2026-12-22T03:00:00Z");
        var source = Source();

        Assert.Null(await source.CheckAsync(Cancel));

        _clock.Advance(TimeSpan.FromHours(19));
        Assert.Equal("1.5", (await source.CheckAsync(Cancel))?.Version);
    }

    [Fact]
    public async Task AnAppTheStoreDoesNotList_OrListsAsAnother_IsNoNews()
    {
        Assert.Null(await Source().CheckAsync(Cancel));

        List("1.5", bundleId: "app.other");
        Assert.Null(await Source().CheckAsync(Cancel));
    }

    [Fact]
    public async Task WithNoCountry_TheStoresOwnChoiceIsAsked()
    {
        List("1.5");
        var source = Source(country: null);

        await source.CheckAsync(Cancel);

        Assert.Equal("https://itunes.apple.com/lookup?bundleId=app.example", Assert.Single(_handler!.Requests).Uri.AbsoluteUri);
    }

    [Fact]
    public async Task AStoreThatDoesNotAnswer_OrAnswersNonsense_CannotTell()
    {
        _status = HttpStatusCode.ServiceUnavailable;
        await Assert.ThrowsAsync<HttpRequestException>(() => Source().CheckAsync(Cancel));

        _status = HttpStatusCode.OK;
        _listing = "<html>busy</html>";
        await Assert.ThrowsAnyAsync<System.Text.Json.JsonException>(() => Source().CheckAsync(Cancel));
    }

    [Fact]
    public async Task APageThatIsNotAWebAddress_IsNotOpened()
    {
        List("1.5", page: "itms-apps://apps.apple.com/app/id1");

        Assert.Equal(new AppUpdate("1.5"), await Source().CheckAsync(Cancel));
    }
}
