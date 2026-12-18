using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.ApplicationModel.DataTransfer;
using Microsoft.Maui.Media;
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

// The platform's own photo picker. It turns the picture the right way up and sizes it down
// before handing it over, and leaves out what the camera wrote about where it was taken.
public sealed class MediaPicturePicker : IPicturePicker
{
    public bool CanPick => true;

    public async Task<byte[]?> PickAsync(int maxSide, CancellationToken cancellationToken = default)
    {
        var picked = await MediaPicker.Default.PickPhotosAsync(new MediaPickerOptions
        {
            SelectionLimit = 1,
            MaximumWidth = maxSide,
            MaximumHeight = maxSide,
            CompressionQuality = 85,
            RotateImage = true,
            PreserveMetaData = false,
        });

        if (picked is not [var file, ..])
            return null;

        await using var stream = await file.OpenReadAsync();
        var bytes = new MemoryStream();
        await stream.CopyToAsync(bytes, cancellationToken);
        return bytes.ToArray();
    }
}

// The platform's own video picker. The video is copied out of the library into the app's
// cache as it is picked, so that its length is known and it can be read from there a piece
// at a time; the copy goes when the file is let go of.
public sealed class MediaVideoPicker(string? folder = null) : IVideoPicker
{
    private bool _tidied;

    private string Folder => folder ?? Path.Combine(FileSystem.Current.CacheDirectory, "picked-videos");

    public bool CanPick => true;

    public async Task<PickedFile?> PickAsync(CancellationToken cancellationToken = default)
    {
        var picked = await MediaPicker.Default.PickVideosAsync(new MediaPickerOptions { SelectionLimit = 1 });
        if (picked is not [var file, ..])
            return null;

        Tidy();
        Directory.CreateDirectory(Folder);
        var path = Path.Combine(Folder, $"{Guid.NewGuid():N}{Path.GetExtension(file.FileName)}");

        try
        {
            await using var source = await file.OpenReadAsync();
            await using var copy = File.Create(path);
            await source.CopyToAsync(copy, cancellationToken);
        }
        catch
        {
            Remove(path);
            throw;
        }

        return new PickedFile(
            file.FileName, file.ContentType, new FileInfo(path).Length, _ => Task.FromResult<Stream>(File.OpenRead(path)), () => Remove(path));
    }

    // Copies an earlier run of the app left behind, having been stopped before it let go of them.
    private void Tidy()
    {
        if (_tidied)
            return;

        _tidied = true;
        try
        {
            if (Directory.Exists(Folder))
                Directory.Delete(Folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void Remove(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // It stays until the app next starts picking.
        }
    }
}

public sealed class MauiLinkOpener : ILinkOpener
{
    public async Task<bool> OpenAsync(Uri address)
    {
        if (!ILinkOpener.IsWebAddress(address))
            return false;

        try
        {
            return await Launcher.Default.OpenAsync(address);
        }
        catch (Exception)
        {
            // Each platform fails in its own way where nothing opens such an address.
            return false;
        }
    }
}
