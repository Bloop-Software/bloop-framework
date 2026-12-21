using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Bloop.Client.Desktop;

public static class DesktopSecureStore
{
    // Picks the operating system's credential store. Linux, and macOS builds that are
    // not code-signed (where the Keychain prompts on every launch), fall back to a
    // file only the current user can read.
    public static ISecureStore Create(string applicationName, bool preferOperatingSystemStore = true)
    {
        if (preferOperatingSystemStore && OperatingSystem.IsMacOS())
            return new MacKeychainSecureStore(applicationName);

        if (OperatingSystem.IsWindows())
            return new WindowsProtectedSecureStore(applicationName);

        return new FileSecureStore(applicationName);
    }

    // On Windows this is the local folder, which stays on the computer. The roaming one
    // follows a domain user to every computer they sign in to and to the server that keeps
    // their profile, and the session and the offline copies with their key would go with
    // it. Elsewhere the two are not told apart in that way, and the folder stays where it was.
    internal static string DataDirectory(string applicationName)
    {
        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), applicationName);

        if (OperatingSystem.IsWindows())
        {
            var roaming = directory;
            directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), applicationName);
            MoveAcross(roaming, directory);
        }

        Directory.CreateDirectory(directory);
        return directory;
    }

    // Brings what an earlier version kept in one folder into the other, so that an install
    // from before the change stays signed in and keeps its preferences, and nothing of it
    // is left behind to roam. Where both hold a file, the one already across is kept. What
    // cannot be moved stays for the next start: the app then starts as a new install would.
    internal static void MoveAcross(string from, string to)
    {
        if (!Directory.Exists(from))
            return;

        try
        {
            MoveFolder(from, to);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    // File by file, because a folder cannot be moved whole to another drive, which is where
    // a redirected roaming folder may be.
    private static void MoveFolder(string from, string to)
    {
        Directory.CreateDirectory(to);

        foreach (var file in Directory.GetFiles(from))
        {
            var target = Path.Combine(to, Path.GetFileName(file));
            if (File.Exists(target))
                File.Delete(file);
            else
                File.Move(file, target);
        }

        foreach (var folder in Directory.GetDirectories(from))
            MoveFolder(folder, Path.Combine(to, Path.GetFileName(folder)));

        Directory.Delete(from);
    }

    internal static string FileNameFor(string key) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32];

    // The new content goes to a sibling file, reaches the disk, and only then replaces the
    // old file in one step, so a crash leaves the old value or the new one, never a part.
    internal static async Task ReplaceFileAsync(string path, Func<Stream, Task> write, UnixFileMode? unixCreateMode = null)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";

        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (unixCreateMode is { } mode && !OperatingSystem.IsWindows())
            options.UnixCreateMode = mode;

        try
        {
            await using (var stream = new FileStream(temporary, options))
            {
                await write(stream);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}

// Values are stored unencrypted, protected only by file permissions. A development
// fallback, not a credential vault.
public sealed class FileSecureStore : ISecureStore
{
    private const UnixFileMode OwnerOnlyFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode OwnerOnlyDirectory = OwnerOnlyFile | UnixFileMode.UserExecute;

    private readonly string _directory;

    public FileSecureStore(string applicationName)
        : this(new DirectoryInfo(Path.Combine(DesktopSecureStore.DataDirectory(applicationName), "store")))
    {
    }

    // For an app that keeps its data somewhere other than the desktop apps' folder.
    public FileSecureStore(DirectoryInfo directory) => _directory = directory.FullName;

    public async Task<string?> GetAsync(string key)
    {
        var path = PathFor(key);
        return File.Exists(path) ? await File.ReadAllTextAsync(path) : null;
    }

    // The file is created private and only then written, so the secret is never
    // readable by others.
    public async Task SetAsync(string key, string value)
    {
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(_directory);
        else
            Directory.CreateDirectory(_directory, OwnerOnlyDirectory);

        var bytes = Encoding.UTF8.GetBytes(value);
        await DesktopSecureStore.ReplaceFileAsync(PathFor(key), stream => stream.WriteAsync(bytes).AsTask(), OwnerOnlyFile);
    }

    public Task RemoveAsync(string key)
    {
        File.Delete(PathFor(key));
        return Task.CompletedTask;
    }

    private string PathFor(string key) => Path.Combine(_directory, DesktopSecureStore.FileNameFor(key));
}

[SupportedOSPlatform("windows")]
public sealed class WindowsProtectedSecureStore(string applicationName) : ISecureStore
{
    private readonly string _directory = Path.Combine(DesktopSecureStore.DataDirectory(applicationName), "store");

    public async Task<string?> GetAsync(string key)
    {
        var path = PathFor(key);
        if (!File.Exists(path))
            return null;

        try
        {
            var plaintext = ProtectedData.Unprotect(
                await File.ReadAllBytesAsync(path), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plaintext);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    public async Task SetAsync(string key, string value)
    {
        Directory.CreateDirectory(_directory);
        var ciphertext = ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser);
        await DesktopSecureStore.ReplaceFileAsync(PathFor(key), stream => stream.WriteAsync(ciphertext).AsTask());
    }

    public Task RemoveAsync(string key)
    {
        File.Delete(PathFor(key));
        return Task.CompletedTask;
    }

    private string PathFor(string key) => Path.Combine(_directory, DesktopSecureStore.FileNameFor(key));
}

[SupportedOSPlatform("macos")]
public sealed partial class MacKeychainSecureStore(string serviceName) : ISecureStore
{
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const int ErrSecSuccess = 0;
    private const int ErrSecItemNotFound = -25300;
    private const int ErrSecDuplicateItem = -25299;

    [LibraryImport(Security)]
    private static partial int SecKeychainFindGenericPassword(
        IntPtr keychain, uint serviceLength, byte[] service, uint accountLength, byte[] account,
        out uint passwordLength, out IntPtr passwordData, out IntPtr item);

    [LibraryImport(Security)]
    private static partial int SecKeychainAddGenericPassword(
        IntPtr keychain, uint serviceLength, byte[] service, uint accountLength, byte[] account,
        uint passwordLength, byte[] password, IntPtr item);

    [LibraryImport(Security)]
    private static partial int SecKeychainItemModifyAttributesAndData(
        IntPtr item, IntPtr attributes, uint length, byte[] data);

    [LibraryImport(Security)]
    private static partial int SecKeychainItemDelete(IntPtr item);

    [LibraryImport(Security)]
    private static partial int SecKeychainItemFreeContent(IntPtr attributes, IntPtr data);

    [LibraryImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static partial void CFRelease(IntPtr reference);

    private readonly byte[] _service = Encoding.UTF8.GetBytes(serviceName);

    public Task<string?> GetAsync(string key)
    {
        var account = Encoding.UTF8.GetBytes(key);
        var status = SecKeychainFindGenericPassword(
            IntPtr.Zero, (uint)_service.Length, _service, (uint)account.Length, account,
            out var length, out var data, out var item);

        if (status == ErrSecItemNotFound)
            return Task.FromResult<string?>(null);

        ThrowIfFailed(status);

        try
        {
            var bytes = new byte[length];
            Marshal.Copy(data, bytes, 0, (int)length);
            return Task.FromResult<string?>(Encoding.UTF8.GetString(bytes));
        }
        finally
        {
            SecKeychainItemFreeContent(IntPtr.Zero, data);
            CFRelease(item);
        }
    }

    public Task SetAsync(string key, string value)
    {
        var account = Encoding.UTF8.GetBytes(key);
        var password = Encoding.UTF8.GetBytes(value);

        var status = SecKeychainFindGenericPassword(
            IntPtr.Zero, (uint)_service.Length, _service, (uint)account.Length, account,
            out _, out var data, out var item);

        if (status == ErrSecItemNotFound)
        {
            var added = SecKeychainAddGenericPassword(
                IntPtr.Zero, (uint)_service.Length, _service, (uint)account.Length, account,
                (uint)password.Length, password, IntPtr.Zero);

            // Another instance added the item between the lookup and the add.
            if (added == ErrSecDuplicateItem)
                return SetAsync(key, value);

            ThrowIfFailed(added);
            return Task.CompletedTask;
        }

        ThrowIfFailed(status);

        try
        {
            ThrowIfFailed(SecKeychainItemModifyAttributesAndData(item, IntPtr.Zero, (uint)password.Length, password));
        }
        finally
        {
            SecKeychainItemFreeContent(IntPtr.Zero, data);
            CFRelease(item);
        }

        return Task.CompletedTask;
    }

    public Task RemoveAsync(string key)
    {
        var account = Encoding.UTF8.GetBytes(key);
        var status = SecKeychainFindGenericPassword(
            IntPtr.Zero, (uint)_service.Length, _service, (uint)account.Length, account,
            out _, out var data, out var item);

        if (status == ErrSecItemNotFound)
            return Task.CompletedTask;

        ThrowIfFailed(status);

        try
        {
            ThrowIfFailed(SecKeychainItemDelete(item));
        }
        finally
        {
            SecKeychainItemFreeContent(IntPtr.Zero, data);
            CFRelease(item);
        }

        return Task.CompletedTask;
    }

    private static void ThrowIfFailed(int status)
    {
        if (status != ErrSecSuccess)
            throw new InvalidOperationException($"Keychain operation failed with status {status}");
    }
}
