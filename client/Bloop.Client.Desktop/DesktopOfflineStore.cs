namespace Bloop.Client.Desktop;

public static class DesktopOfflineStore
{
    // In the per-user folder the preferences are kept in, under the secure store's key.
    public static IOfflineStore Create(string applicationName, ISecureStore keys) =>
        new FileOfflineStore(Path.Combine(DesktopSecureStore.DataDirectory(applicationName), "offline"), keys);
}
