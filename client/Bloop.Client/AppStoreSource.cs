using System.Globalization;
using System.Text.Json;

namespace Bloop.Client;

// Apple's public listing of an app in its store, asked once a day. It says what the store
// offers everyone, so it is for a copy that came from the store: a copy from TestFlight gets
// its builds, and the news of them, from TestFlight.
public sealed class AppStoreSource(
    HttpClient http, AppBuild running, string bundleId, TimeProvider timeProvider, ILinkOpener? links = null, string? country = null)
    : IAppUpdateSource
{
    public static readonly Uri Lookup = new("https://itunes.apple.com/lookup");

    public string Name => "store";

    public TimeSpan Every { get; } = TimeSpan.FromDays(1);

    public TimeSpan OnReturnAfter { get; } = TimeSpan.FromDays(1);

    // Apple lists a version some hours before every device is offered it.
    public TimeSpan Settled { get; init; } = TimeSpan.FromDays(1);

    public async Task<AppUpdate?> CheckAsync(CancellationToken cancellationToken = default)
    {
        // An app is listed per country's store, and not in one it is not sold in.
        var address = $"{Lookup}?bundleId={Uri.EscapeDataString(bundleId)}"
            + (country is { Length: 2 } ? $"&country={Uri.EscapeDataString(country.ToLowerInvariant())}" : "");

        using var response = await http.GetAsync(address, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var listing = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken);

        if (!listing.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var app in results.EnumerateArray())
        {
            if (Text(app, "bundleId") != bundleId || Text(app, "version") is not { } version)
                continue;

            if (!VersionNumbers.IsBelow(running.Version, version))
                return null;

            if (DateTimeOffset.TryParse(
                    Text(app, "currentVersionReleaseDate"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var released)
                && timeProvider.GetUtcNow() - released < Settled)
            {
                return null;
            }

            return new AppUpdate(
                version,
                Address: Uri.TryCreate(Text(app, "trackViewUrl"), UriKind.Absolute, out var page) && page.Scheme == Uri.UriSchemeHttps
                    ? page
                    : null);
        }

        return null;
    }

    public async Task ApplyAsync(AppUpdate update, CancellationToken cancellationToken = default)
    {
        if (update.Address is { } address && links != null)
            await links.OpenAsync(address);
    }

    private static string? Text(JsonElement app, string name) =>
        app.ValueKind == JsonValueKind.Object && app.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
