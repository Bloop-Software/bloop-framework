using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Bloop.Client;

// Where the device keeps copies of what the server answered, by address. A copy that
// cannot be kept or read is simply not there. OfflineCopies never calls it concurrently.
public interface IOfflineStore
{
    Task<string?> ReadAsync(string key);

    Task WriteAsync(string key, string value);

    // Afterwards no copy can be read, even one whose deletion failed.
    Task ClearAsync();
}

// Answers the app has already been given, kept on the device so they can still be looked
// at without a connection. Only reads are kept: a change made offline is a WaitingChange,
// which the app keeps elsewhere. Clear them whenever the signed-in person changes; a copy
// on its way when they are cleared is dropped.
public sealed class OfflineCopies(IOfflineStore? store = null)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _epoch;
    private int _isOffline;

    // Raised on whichever thread noticed the change.
    public event EventHandler? IsOfflineChanged;

    // The server could not be reached the last time a copy was asked for.
    public bool IsOffline => Volatile.Read(ref _isOffline) == 1;

    internal int Epoch => Volatile.Read(ref _epoch);

    public async Task ClearAsync()
    {
        Interlocked.Increment(ref _epoch);
        SetOffline(false);

        if (store == null)
            return;

        await _gate.WaitAsync();
        try
        {
            await store.ClearAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    internal void SetOffline(bool offline)
    {
        if (Interlocked.Exchange(ref _isOffline, offline ? 1 : 0) != (offline ? 1 : 0))
            IsOfflineChanged?.Invoke(this, EventArgs.Empty);
    }

    internal Task SaveAsync<T>(string key, T value, JsonTypeInfo<T> type, int epoch) =>
        WriteAsync(key, () => JsonSerializer.Serialize(value, type), epoch);

    // Written over rather than deleted: null reads as no copy.
    internal Task DropAsync(string key, int epoch) => WriteAsync(key, () => "null", epoch);

    private async Task WriteAsync(string key, Func<string> value, int epoch)
    {
        if (store == null)
            return;

        await _gate.WaitAsync();
        try
        {
            if (epoch == Epoch)
                await store.WriteAsync(key, value());
        }
        catch (Exception)
        {
            // A copy that cannot be kept is no reason to fail the answer it is a copy of.
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task<(bool Found, T? Value)> LoadAsync<T>(string key, JsonTypeInfo<T> type, int epoch)
    {
        if (store == null)
            return default;

        await _gate.WaitAsync();
        try
        {
            if (epoch != Epoch || await store.ReadAsync(key) is not { } json)
                return default;

            return JsonSerializer.Deserialize(json, type) is { } value ? (true, value) : default;
        }
        catch (Exception)
        {
            // Unreadable, or kept by an older version of the app in another shape.
            return default;
        }
        finally
        {
            _gate.Release();
        }
    }
}
