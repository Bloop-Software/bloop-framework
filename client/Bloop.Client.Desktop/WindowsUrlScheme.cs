using Microsoft.Win32;
using System.Runtime.Versioning;

namespace Bloop.Client.Desktop;

// Registers a URL scheme for the current user, so Windows starts the app with links such
// as synchrone://app/invite/{code}. Done at every start, so the registration follows the
// app wherever it was installed or moved to.
public static class WindowsUrlScheme
{
    [SupportedOSPlatform("windows")]
    public static void Register(string scheme, string description, string executablePath)
    {
        foreach (var (key, name, value) in Entries(scheme, description, executablePath))
        {
            using var registryKey = Registry.CurrentUser.CreateSubKey(key);
            registryKey.SetValue(name, value);
        }
    }

    internal static IReadOnlyList<(string Key, string Name, string Value)> Entries(
        string scheme, string description, string executablePath)
    {
        if (scheme.Length == 0 || !char.IsAsciiLetter(scheme[0]) || !scheme.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '-' or '.'))
            throw new ArgumentException($"\"{scheme}\" is not a URL scheme", nameof(scheme));
        if (executablePath.Contains('"'))
            throw new ArgumentException("The app's path cannot contain a quotation mark", nameof(executablePath));

        var root = $@"Software\Classes\{scheme}";
        return
        [
            (root, "", $"URL:{description}"),
            (root, "URL Protocol", ""),
            ($@"{root}\shell\open\command", "", $"\"{executablePath}\" \"%1\""),
        ];
    }
}
