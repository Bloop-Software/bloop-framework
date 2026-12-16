using System.Net;
using System.Text;
using Xunit;

namespace Bloop.Client.Tests;

public class OfflineCopiesTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"bloop-offline-{Guid.NewGuid():N}");
    private readonly InMemorySecureStore _keys = new();
    private bool _serverDown;
    private HttpStatusCode _refusal = HttpStatusCode.OK;

    private sealed class WidgetApi(HttpClient http, ApiEndpoint endpoint, OfflineCopies offline)
        : ApiClientBase(http, endpoint, offline)
    {
        public Task<Widget> GetWidgetAsync(int id) => GetOrCopyAsync($"widgets/{id}", TestJsonContext.Default.Widget);
    }

    private (WidgetApi Api, OfflineCopies Copies) Start(IOfflineStore store, int size = 3)
    {
        var copies = new OfflineCopies(store);
        var handler = new RecordingHandler(request => _serverDown
            ? throw new HttpRequestException("unreachable")
            : new HttpResponseMessage(_refusal)
            {
                Content = new StringContent(
                    $$"""{"name":"{{request.RequestUri!.Segments[^1]}}","size":{{size}}}""", Encoding.UTF8, "application/json"),
            });
        return (new WidgetApi(new HttpClient(handler), new ApiEndpoint { BaseAddress = new Uri("https://host.example/") }, copies), copies);
    }

    private FileOfflineStore Store(int maxFiles = 1000) => new(_folder, _keys, maxFiles);

    [Fact]
    public async Task WhatWasSeen_IsShownWhenTheServerCannotBeReached_AndTheAppSaysItIsOffline()
    {
        var (api, copies) = Start(Store());
        var changes = 0;
        copies.IsOfflineChanged += (_, _) => changes++;
        Assert.Equal(new Widget("1", 3), await api.GetWidgetAsync(1));

        _serverDown = true;

        Assert.Equal(new Widget("1", 3), await api.GetWidgetAsync(1));
        Assert.True(copies.IsOffline);
        await Assert.ThrowsAsync<HttpRequestException>(() => api.GetWidgetAsync(2));

        _serverDown = false;
        await api.GetWidgetAsync(2);
        Assert.False(copies.IsOffline);
        Assert.Equal(2, changes);
    }

    [Fact]
    public async Task WhatWasKept_CanBeReadWithoutAskingTheServer_AndIsNullWhereNothingWas()
    {
        var (api, copies) = Start(Store());
        Assert.Null(await api.KeptAsync(() => api.GetWidgetAsync(1)));
        await api.GetWidgetAsync(1);

        var (newer, _) = Start(Store(), size: 9);
        Assert.Equal(new Widget("1", 3), await newer.KeptAsync(() => newer.GetWidgetAsync(1)));
        Assert.Null(await newer.KeptAsync(() => newer.GetWidgetAsync(2)));

        Assert.Equal(new Widget("1", 9), await newer.GetWidgetAsync(1));
        Assert.Equal(new Widget("1", 9), await newer.KeptAsync(() => newer.GetWidgetAsync(1)));
        Assert.False(copies.IsOffline);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, false)]
    [InlineData(HttpStatusCode.NotFound, false)]
    [InlineData(HttpStatusCode.Unauthorized, true)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.InternalServerError, true)]
    public async Task WhatTheServerWillNoLongerGive_IsNotKept(HttpStatusCode status, bool stays)
    {
        var (api, _) = Start(Store());
        await api.GetWidgetAsync(1);

        _refusal = status;
        await Assert.ThrowsAsync<ApiException>(() => api.GetWidgetAsync(1));

        Assert.Equal(stays, await api.KeptAsync(() => api.GetWidgetAsync(1)) != null);
    }

    [Fact]
    public async Task Copies_OutliveTheApp_AreUnreadableOnDisk_AndGoWhenCleared()
    {
        var (api, _) = Start(Store());
        await api.GetWidgetAsync(1);

        var (restarted, copies) = Start(Store());
        _serverDown = true;
        Assert.Equal(new Widget("1", 3), await restarted.GetWidgetAsync(1));
        Assert.All(Directory.GetFiles(_folder), file => Assert.DoesNotContain("size", File.ReadAllText(file)));

        await copies.ClearAsync();

        Assert.False(Directory.Exists(_folder));
        Assert.Null(await _keys.GetAsync("bloop.offline-copies"));
        await Assert.ThrowsAsync<HttpRequestException>(() => restarted.GetWidgetAsync(1));
    }

    [Fact]
    public async Task AFileLeftBehindByAFailedClear_CannotBeReadOnceTheKeyIsGone()
    {
        var store = Store();
        await store.WriteAsync("https://host.example/widgets/1", "kept");
        var leftBehind = Directory.GetFiles(_folder).Single();
        var bytes = await File.ReadAllBytesAsync(leftBehind, TestContext.Current.CancellationToken);

        await store.ClearAsync();
        Directory.CreateDirectory(_folder);
        await File.WriteAllBytesAsync(leftBehind, bytes, TestContext.Current.CancellationToken);

        Assert.Null(await Store().ReadAsync("https://host.example/widgets/1"));
    }

    [Fact]
    public async Task AnAnswerOnItsWayWhenTheCopiesAreCleared_IsNotKept()
    {
        var store = new InMemoryOfflineStore();
        var copies = new OfflineCopies(store);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new WidgetApi(
            new HttpClient(new HeldHandler(reached, release.Task)),
            new ApiEndpoint { BaseAddress = new Uri("https://host.example/") },
            copies);

        var fetching = api.GetWidgetAsync(1);
        await reached.Task;
        await copies.ClearAsync();
        release.SetResult();

        Assert.Equal(new Widget("held", 1), await fetching);
        Assert.Empty(store.Values);
    }

    [Fact]
    public async Task OnlyTheNewestCopiesAreKept_PastTheLimit()
    {
        var store = Store(maxFiles: 10);
        for (var i = 0; i < 60; i++)
            await store.WriteAsync($"key-{i}", "value");

        Assert.Equal(10, Directory.GetFiles(_folder).Length);
        Assert.Equal("value", await store.ReadAsync("key-59"));
    }

    private sealed class HeldHandler(TaskCompletionSource reached, Task release) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            reached.SetResult();
            await release;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"name":"held","size":1}""", Encoding.UTF8, "application/json"),
            };
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }
}
