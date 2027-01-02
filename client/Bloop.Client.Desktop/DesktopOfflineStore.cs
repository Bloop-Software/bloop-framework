namespace Bloop.Client.Desktop;

public static class DesktopOfflineStore
{
    // In the per-user folder the preferences are kept in, under the secure store's key.
    public static IOfflineStore Create(string applicationName, ISecureStore keys) =>
        new FileOfflineStore(Path.Combine(DesktopSecureStore.DataDirectory(applicationName), "offline"), keys);

    // Beside them, and not theirs to clear: what someone made before they had an account.
    public static IDeviceDocument CreateDocument(string applicationName, ISecureStore keys) =>
        StoredDeviceDocument.In(Path.Combine(DesktopSecureStore.DataDirectory(applicationName), "on-device"), keys);

    // And what a signed-in person changed while the server could not be reached.
    public static WaitingDocument CreateWaitingDocument(string applicationName, ISecureStore keys) =>
        WaitingDocument.In(Path.Combine(DesktopSecureStore.DataDirectory(applicationName), "waiting"), keys);
}
