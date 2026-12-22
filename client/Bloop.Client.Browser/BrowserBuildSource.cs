using System.Runtime.Versioning;

namespace Bloop.Client.Browser;

// A page keeps running the build it loaded for as long as it stays open. The site names the
// build it serves now in build.json, and loading the page again gets that one.
[SupportedOSPlatform("browser")]
public sealed class BrowserBuildSource(AppBuild running) : IAppUpdateSource
{
    public string Name => "build";

    public TimeSpan Every => TimeSpan.FromMinutes(15);

    public TimeSpan OnReturnAfter => TimeSpan.FromMinutes(1);

    public async Task<AppUpdate?> CheckAsync(CancellationToken cancellationToken = default)
    {
        var latest = await BrowserInterop.LatestBuildAsync();
        if (latest.Length == 0)
            throw new HttpRequestException("The site did not say which build it serves");

        return latest == running.Version ? null : new AppUpdate(latest);
    }

    public Task ApplyAsync(AppUpdate update, CancellationToken cancellationToken = default)
    {
        BrowserInterop.Reload();
        return Task.CompletedTask;
    }
}
