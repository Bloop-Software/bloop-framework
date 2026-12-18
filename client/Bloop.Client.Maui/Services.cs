using System.Text;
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
    private readonly PickedCopies _copies = new("picked-videos", folder);

    public bool CanPick => true;

    public async Task<PickedFile?> PickAsync(CancellationToken cancellationToken = default)
    {
        var picked = await MediaPicker.Default.PickVideosAsync(new MediaPickerOptions { SelectionLimit = 1 });
        return picked is [var file, ..] ? await _copies.CopyAsync(file, cancellationToken) : null;
    }
}

// The platform's own file picker, which reaches the device's files and whatever other apps
// offer theirs through it. The file is copied into the app's cache as it is picked, as a
// video is.
public sealed class MauiFilePicker(string? folder = null) : IFilePicker
{
    private readonly PickedCopies _copies = new("picked-files", folder);

    public bool CanPick => true;

    // Apple's file picker shows the Files app's places, of which the photo library is not one.
    public bool ReachesPhotos => DeviceInfo.Current.Platform != DevicePlatform.iOS && DeviceInfo.Current.Platform != DevicePlatform.MacCatalyst;

    public async Task<PickedFile?> PickAsync(IReadOnlyList<PickableFileType> types, CancellationToken cancellationToken = default)
    {
        var extensions = types.Select(type => type.Extension).Distinct().ToList();
        var contentTypes = types.Select(type => type.ContentType).Distinct().ToList();
        var apple = AppleFileTypes.Of(extensions);

        var file = await FilePicker.Default.PickAsync(new PickOptions
        {
            FileTypes = new FilePickerFileType(new Dictionary<DevicePlatform, IEnumerable<string>>
            {
                [DevicePlatform.iOS] = apple,
                [DevicePlatform.MacCatalyst] = apple,
                [DevicePlatform.Android] = contentTypes,
                [DevicePlatform.WinUI] = extensions,
            }),
        });

        return file == null ? null : await _copies.CopyAsync(file, cancellationToken);
    }
}

// What Apple's pickers call each kind of file. A kind that has no name here is asked for as
// any file at all, since a picker shows nothing it was not told of.
public static class AppleFileTypes
{
    public const string AnyFile = "public.data";

    private static readonly Dictionary<string, string[]> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"] = ["public.jpeg"],
        [".jpeg"] = ["public.jpeg"],
        [".png"] = ["public.png"],
        [".gif"] = ["com.compuserve.gif"],
        [".webp"] = ["org.webmproject.webp"],
        [".heic"] = ["public.heic"],
        [".mp4"] = ["public.mpeg-4"],
        [".m4v"] = ["com.apple.m4v-video"],
        [".mov"] = ["com.apple.quicktime-movie"],
        [".webm"] = ["org.webmproject.webm"],
        [".pdf"] = ["com.adobe.pdf"],
        [".md"] = ["net.daringfireball.markdown"],
        [".txt"] = ["public.plain-text"],
        [".log"] = ["com.apple.log"],
        [".json"] = ["public.json"],
        [".xml"] = ["public.xml"],
        // Mail names its messages, and on a device without Mail nothing does.
        [".eml"] = ["com.apple.mail.email", Unclaimed(".eml")],
        [".doc"] = ["com.microsoft.word.doc"],
        [".docx"] = ["org.openxmlformats.wordprocessingml.document"],
        [".xls"] = ["com.microsoft.excel.xls"],
        [".xlsx"] = ["org.openxmlformats.spreadsheetml.sheet"],
    };

    public static IReadOnlyList<string> Of(IEnumerable<string> extensions)
    {
        var names = new List<string>();

        foreach (var extension in extensions)
        {
            foreach (var name in Known.GetValueOrDefault(extension) ?? [AnyFile])
            {
                if (!names.Contains(name))
                    names.Add(name);
            }
        }

        return names;
    }

    // The name the system makes up for files with an ending that no installed app has
    // claimed: "some data with this ending", written in its own base 32.
    public static string Unclaimed(string extension)
    {
        const string digits = "abcdefghkmnpqrstuvwxyz0123456789";
        var name = new StringBuilder("dyn.a");
        var held = 0;
        var bits = 0;

        foreach (var value in Encoding.UTF8.GetBytes($"?0=6:1={extension.TrimStart('.').ToLowerInvariant()}"))
        {
            held = (held << 8) | value;
            bits += 8;

            while (bits >= 5)
            {
                bits -= 5;
                name.Append(digits[(held >> bits) & 31]);
            }
        }

        if (bits > 0)
            name.Append(digits[(held << (5 - bits)) & 31]);

        return name.ToString();
    }
}

// Copies of picked files in a folder of the app's cache, each kept until it is let go of.
internal sealed class PickedCopies(string name, string? folder = null)
{
    private bool _tidied;

    private string Folder => folder ?? Path.Combine(FileSystem.Current.CacheDirectory, name);

    public async Task<PickedFile> CopyAsync(FileResult file, CancellationToken cancellationToken)
    {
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
