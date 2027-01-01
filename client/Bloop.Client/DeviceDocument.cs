namespace Bloop.Client;

// One document that exists only on this device: what someone made in the app before they
// had an account. Unlike the offline copies it is nobody else's to clear; it stays until
// it is removed. A document that cannot be read is not there.
public interface IDeviceDocument
{
    Task<string?> ReadAsync();

    // Replaces the whole document.
    Task WriteAsync(string value);

    Task RemoveAsync();
}

// Where the app can be open more than once over the same document, as in the tabs of a
// browser, each keeps a copy of its own and writes the whole of it back, so only one of
// them at a time may change it: the first to ask, until it closes.
public interface IDeviceDocumentHold
{
    // True when this one has the document, now or from an earlier asking.
    Task<bool> TakeAsync();
}

// Kept in a store of its own, which holds nothing else.
public sealed class StoredDeviceDocument(IOfflineStore store, string name = "document") : IDeviceDocument
{
    public const string KeyName = "bloop.on-device";

    // In a folder of its own, which must not be one the system clears to make room, and
    // under a key of its own, so that clearing the offline copies leaves it readable.
    public static StoredDeviceDocument In(string folder, ISecureStore keys, string keyName = KeyName) =>
        new(new FileOfflineStore(folder, keys, keyName: keyName));

    public Task<string?> ReadAsync() => store.ReadAsync(name);

    public Task WriteAsync(string value) => store.WriteAsync(name, value);

    public Task RemoveAsync() => store.ClearAsync();
}

// Kept beside the device's secrets, for platforms whose secure store takes values of any size.
public sealed class SecretDeviceDocument(ISecureStore store, string name) : IDeviceDocument
{
    public Task<string?> ReadAsync() => store.GetAsync(name);

    public Task WriteAsync(string value) => store.SetAsync(name, value);

    public Task RemoveAsync() => store.RemoveAsync(name);
}

public sealed class InMemoryDeviceDocument : IDeviceDocument
{
    private string? _value;

    public Task<string?> ReadAsync() => Task.FromResult(_value);

    public Task WriteAsync(string value)
    {
        _value = value;
        return Task.CompletedTask;
    }

    public Task RemoveAsync()
    {
        _value = null;
        return Task.CompletedTask;
    }
}
