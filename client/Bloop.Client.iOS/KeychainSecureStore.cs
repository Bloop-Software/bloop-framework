using Foundation;
using Security;

namespace Bloop.Client.iOS;

// Small secrets in the Keychain. They stay on this device: they are neither synced to
// other devices nor restored onto a new one, and they can be read once the device has
// been unlocked after starting, so a refresh can happen while the app is in the background.
public sealed class KeychainSecureStore(string service) : ISecureStore
{
    public Task<string?> GetAsync(string key)
    {
        var data = SecKeyChain.QueryAsData(Record(key), false, out var status);

        return Task.FromResult(status == SecStatusCode.Success && data != null
            ? NSString.FromData(data, NSStringEncoding.UTF8)?.ToString()
            : null);
    }

    public Task SetAsync(string key, string value)
    {
        var data = NSData.FromString(value, NSStringEncoding.UTF8);
        var status = SecKeyChain.Update(Record(key), new SecRecord { ValueData = data });

        if (status == SecStatusCode.ItemNotFound)
        {
            var record = Record(key);
            record.ValueData = data;
            record.Accessible = SecAccessible.AfterFirstUnlockThisDeviceOnly;
            status = SecKeyChain.Add(record);
        }

        if (status != SecStatusCode.Success)
            throw new IOException($"The Keychain did not keep the value ({status})");

        return Task.CompletedTask;
    }

    public Task RemoveAsync(string key)
    {
        var status = SecKeyChain.Remove(Record(key));
        if (status is not (SecStatusCode.Success or SecStatusCode.ItemNotFound))
            throw new IOException($"The Keychain did not remove the value ({status})");

        return Task.CompletedTask;
    }

    private SecRecord Record(string key) => new(SecKind.GenericPassword) { Service = service, Account = key };
}
