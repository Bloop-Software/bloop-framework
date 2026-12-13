using Microsoft.Maui.ApplicationModel.DataTransfer;
using Microsoft.Maui.Storage;

namespace Bloop.Client.Maui;

public sealed class MauiThemeApplier : IThemeApplier
{
    public void Apply(ThemeChoice theme)
    {
        if (Application.Current is not { } application)
            return;

        application.UserAppTheme = theme switch
        {
            ThemeChoice.Light => AppTheme.Light,
            ThemeChoice.Dark => AppTheme.Dark,
            _ => AppTheme.Unspecified,
        };
    }
}

public sealed class MauiClipboardWriter : IClipboardWriter
{
    public Task SetTextAsync(string text) => Clipboard.Default.SetTextAsync(text);
}

// Hands the file to the platform's share sheet, from which it can be saved to Files, a
// folder or another app. Whether it was saved there, the platform does not say, and the
// sheet reads the file after it has opened, so the copy stays until the next export or
// until ForgetShared, which the app calls when it starts and when someone signs out.
public sealed class ShareFileSaver(string? folder = null) : IFileSaver
{
    private string Folder => folder ?? Path.Combine(FileSystem.Current.CacheDirectory, "exports");

    public bool CanSave => true;

    public async Task<bool> SaveAsync(
        string suggestedName, Func<Stream, CancellationToken, Task> write, CancellationToken cancellationToken = default)
    {
        ForgetShared();
        Directory.CreateDirectory(Folder);
        var path = Path.Combine(Folder, Path.GetFileName(suggestedName));

        try
        {
            await using var file = File.Create(path);
            await write(file, cancellationToken);
        }
        catch
        {
            File.Delete(path);
            throw;
        }

        await Share.Default.RequestAsync(new ShareFileRequest(suggestedName, new ShareFile(path)));
        return true;
    }

    public void ForgetShared()
    {
        try
        {
            if (Directory.Exists(Folder))
                Directory.Delete(Folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A file the share sheet still has open stays until the next time.
        }
    }
}
