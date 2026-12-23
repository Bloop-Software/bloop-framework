using System.Globalization;

namespace Bloop.Client;

// The app that is running. Platform is one of AppPlatforms. Version is what the place the
// app came from calls this build: a store's version number, or the id a site gives each
// publish.
public sealed record AppBuild(string Platform, string Version);

public static class AppPlatforms
{
    public const string Ios = "ios";
    public const string Android = "android";
    public const string Mac = "mac";
    public const string Windows = "windows";
    public const string Linux = "linux";
    public const string Browser = "browser";
}

// A build newer than the one running. Required means the running one may no longer be used.
// Address is where it is got from, where its source opens one.
public sealed record AppUpdate(string Version, bool Required = false, Uri? Address = null);

// One place an app learns of a newer build, and how it gets it: a page loads again, a store
// app opens its store.
public interface IAppUpdateSource
{
    // Names what was last found here among the device's preferences, so it never changes
    // once shipped.
    string Name { get; }

    // How long to leave between checks while the app stays open.
    TimeSpan Every { get; }

    // How long after a check coming back to the app may check again.
    TimeSpan OnReturnAfter { get; }

    // Null when the running build is the newest. Throws when it cannot tell.
    Task<AppUpdate?> CheckAsync(CancellationToken cancellationToken = default);

    Task ApplyAsync(AppUpdate update, CancellationToken cancellationToken = default);
}

// Asks each source now and then, remembers the answers across starts, so that a source asked
// once a day is not asked again by every start, and says which update to tell the person of.
public sealed class AppUpdateWatcher(
    IEnumerable<IAppUpdateSource> sources, AppBuild running, IDevicePreferences preferences, TimeProvider timeProvider)
{
    private readonly State[] _states = [.. sources.Select(source => new State(source))];
    private bool _started;

    public event Action? Changed;

    // Null when the running build is current, or when the person has set the news aside.
    public AppUpdate? Update { get; private set; }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        await StartAsync(cancellationToken);
        if (_states.Length == 0)
            return;

        using var timer = new PeriodicTimer(_states.Min(state => state.Source.Every), timeProvider);
        while (await timer.WaitForNextTickAsync(cancellationToken))
            await TickAsync(cancellationToken);
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (!_started)
        {
            _started = true;
            foreach (var state in _states)
                Restore(state);
            Publish();
        }

        return TickAsync(cancellationToken);
    }

    public Task TickAsync(CancellationToken cancellationToken = default) =>
        CheckAsync(source => source.Every, cancellationToken);

    // The app is in front of the person again.
    public Task ReturnedAsync(CancellationToken cancellationToken = default) =>
        _started ? CheckAsync(source => source.OnReturnAfter, cancellationToken) : Task.CompletedTask;

    public Task ApplyAsync(CancellationToken cancellationToken = default) =>
        Update is { } update && _states.FirstOrDefault(state => state.Found == update) is { } from
            ? from.Source.ApplyAsync(update, cancellationToken)
            : Task.CompletedTask;

    // A required update cannot be set aside. Another is not mentioned again until a newer
    // one than it is found.
    public void SetAside()
    {
        if (Update is not { Required: false } update)
            return;

        var from = _states.Where(state => state.Found == update).ToList();
        foreach (var state in from)
            state.Aside = update.Version;
        Publish();

        foreach (var state in from)
            preferences.Set(AsideKey(state), update.Version);
    }

    private async Task CheckAsync(Func<IAppUpdateSource, TimeSpan> gap, CancellationToken cancellationToken)
    {
        foreach (var state in _states)
        {
            // A clock that has gone backwards says nothing about how long ago the check was.
            // Someone held up by a required update is let through as soon as it is lifted,
            // so that one is asked about on every occasion.
            var now = timeProvider.GetUtcNow();
            if (state.Checking
                || (state.Found is not { Required: true } && state.CheckedAt is { } at && now >= at && now - at < gap(state.Source)))
            {
                continue;
            }

            state.Checking = true;
            try
            {
                state.Found = await state.Source.CheckAsync(cancellationToken);
                state.CheckedAt = now;
                Keep(state);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // It could not tell, for want of a connection or of the store, or the request
                // timed out, which HttpClient reports as a cancellation nobody asked for:
                // what it found before stands, and the next occasion asks again.
            }
            finally
            {
                state.Checking = false;
            }
        }

        Publish();
    }

    private void Publish()
    {
        var update =
            _states.Select(state => state.Found).FirstOrDefault(found => found is { Required: true })
            ?? _states.Where(state => state.Found is { } found && found.Version != state.Aside)
                .Select(state => state.Found).FirstOrDefault();
        if (update == Update)
            return;

        Update = update;
        Changed?.Invoke();
    }

    // What a different build found says nothing of this one, which may be the update itself.
    private void Restore(State state)
    {
        if (preferences.Get(Key(state))?.Split('\n') is not [var at, var build, var version, var required, var address]
            || build != running.Version
            || !long.TryParse(at, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            || ticks > DateTimeOffset.MaxValue.Ticks)
        {
            return;
        }

        state.CheckedAt = new DateTimeOffset(ticks, TimeSpan.Zero);
        state.Found = version.Length == 0
            ? null
            : new AppUpdate(version, required == "1", Uri.TryCreate(address, UriKind.Absolute, out var from) ? from : null);
        state.Aside = preferences.Get(AsideKey(state));
    }

    private void Keep(State state) => preferences.Set(Key(state), string.Join('\n',
        state.CheckedAt!.Value.UtcTicks.ToString(CultureInfo.InvariantCulture),
        running.Version,
        state.Found?.Version ?? "",
        state.Found is { Required: true } ? "1" : "0",
        state.Found?.Address?.AbsoluteUri ?? ""));

    private static string Key(State state) => $"update.{state.Source.Name}";

    private static string AsideKey(State state) => $"update.{state.Source.Name}.aside";

    private sealed class State(IAppUpdateSource source)
    {
        public IAppUpdateSource Source { get; } = source;

        public DateTimeOffset? CheckedAt { get; set; }

        public AppUpdate? Found { get; set; }

        public string? Aside { get; set; }

        public bool Checking { get; set; }
    }
}
