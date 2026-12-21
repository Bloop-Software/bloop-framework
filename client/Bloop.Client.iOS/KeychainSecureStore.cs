using Foundation;
using Security;
using UIKit;

namespace Bloop.Client.iOS;

// Small secrets in the Keychain. They stay on this device: they are neither synced to
// other devices nor restored onto a new one, and they can be read once the device has
// been unlocked after starting, so a refresh can happen while the app is in the background.
//
// The Keychain keeps them when the app is deleted, and the app's preferences go with the
// app. So the first store made by an install removes what an earlier install left, and
// notes in the preferences that it has: deleting the app signs it out.
public sealed class KeychainSecureStore : ISecureStore
{
    private readonly string _service;

    public KeychainSecureStore(string service)
    {
        _service = service;
        ForgetAnEarlierInstall();
    }

    // macOS opens the Keychain only to an app that a provisioning profile entitles to it,
    // which a Mac build signed by no team is not. A read of what is not there is answered
    // as usual even then, so the question is put as a removal.
    public static bool IsAvailable(string service) =>
        SecKeyChain.Remove(new SecRecord(SecKind.GenericPassword) { Service = service, Account = "availability" })
            != SecStatusCode.MissingEntitlement;

    private void ForgetAnEarlierInstall()
    {
        var defaults = NSUserDefaults.StandardUserDefaults;
        var marker = $"{_service}.keychain-in-use";
        if (defaults.BoolForKey(marker))
            return;

        // Until the device has been unlocked the preferences read as empty, though this
        // install may have noted its use long ago: nothing is removed on the strength of
        // that, and the question is asked again at the next start.
        var unlocked = false;
        defaults.InvokeOnMainThread(() => unlocked = UIApplication.SharedApplication.ProtectedDataAvailable);
        if (!unlocked)
            return;

        var status = SecKeyChain.Remove(new SecRecord(SecKind.GenericPassword) { Service = _service });
        if (status is SecStatusCode.Success or SecStatusCode.ItemNotFound)
            defaults.SetBool(true, marker);
    }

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

    private SecRecord Record(string key) => new(SecKind.GenericPassword) { Service = _service, Account = key };
}
