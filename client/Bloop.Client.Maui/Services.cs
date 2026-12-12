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
// folder or another app. Whether it was saved there, the platform does not say.
public sealed class ShareFileSaver : IFileSaver
{
    public bool CanSave => true;

    public async Task<bool> SaveAsync(
        string suggestedName, Func<Stream, CancellationToken, Task> write, CancellationToken cancellationToken = default)
    {
        var folder = Path.Combine(FileSystem.Current.CacheDirectory, "exports");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, Path.GetFileName(suggestedName));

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
}
