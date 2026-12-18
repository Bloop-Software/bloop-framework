using System.Text;

namespace Bloop.Files;

// Whether a file starts the way a file of the type it claims to be does. This catches a
// file renamed to pass as another kind, not one that is harmful in the format it really
// is: that takes a scan of the whole file.
public static class FileSignatures
{
    // Enough of a file to tell any of the types known here.
    public const int BytesNeeded = 4096;

    private const int PdfHeaderWithin = 1024;

    private static readonly string[] HeicBrands = ["heic", "heix", "hevc", "hevx", "heim", "heis", "mif1", "msf1"];

    // QuickTime files may start with any of these instead of a file type box.
    private static readonly string[] MovieAtoms = ["ftyp", "moov", "mdat", "free", "wide", "skip", "pnot"];

    private static readonly string[] TextTypes = ["application/json", "application/xml", "message/rfc822"];

    public static bool IsKnown(string contentType) => contentType switch
    {
        "image/jpeg" or "image/png" or "image/gif" or "image/webp" or "image/heic"
            or "video/mp4" or "video/quicktime" or "video/webm"
            or "application/pdf" or "application/msword" or "application/vnd.ms-excel"
            or "application/vnd.openxmlformats-officedocument.wordprocessingml.document"
            or "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" => true,
        _ => IsTextType(contentType),
    };

    public static bool Matches(string contentType, ReadOnlySpan<byte> start) => contentType switch
    {
        _ when start.IsEmpty => false,
        "image/jpeg" => start.StartsWith<byte>([0xFF, 0xD8, 0xFF]),
        "image/png" => start.StartsWith<byte>([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]),
        "image/gif" => start.StartsWith("GIF87a"u8) || start.StartsWith("GIF89a"u8),
        "image/webp" => start.StartsWith("RIFF"u8) && At(start, 8, "WEBP"),
        "image/heic" => At(start, 4, "ftyp") && AnyAt(start, 8, HeicBrands),
        "video/mp4" or "video/quicktime" => AnyAt(start, 4, MovieAtoms),
        "video/webm" => start.StartsWith<byte>([0x1A, 0x45, 0xDF, 0xA3]),
        "application/pdf" => start[..Math.Min(start.Length, PdfHeaderWithin)].IndexOf("%PDF-"u8) >= 0,
        "application/msword" or "application/vnd.ms-excel" =>
            start.StartsWith<byte>([0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1]),
        "application/vnd.openxmlformats-officedocument.wordprocessingml.document"
            or "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" => start.StartsWith<byte>([0x50, 0x4B, 0x03, 0x04]),
        _ => IsTextType(contentType) && IsText(start),
    };

    private static bool IsTextType(string contentType) =>
        contentType.StartsWith("text/", StringComparison.Ordinal) || TextTypes.Contains(contentType);

    // Text in any single-byte or UTF-8 encoding has no zero bytes and none of the control
    // characters that only binary formats use; UTF-16 says what it is in its first two.
    private static bool IsText(ReadOnlySpan<byte> start)
    {
        if (start.StartsWith<byte>([0xFF, 0xFE]) || start.StartsWith<byte>([0xFE, 0xFF]))
            return true;

        foreach (var value in start)
        {
            if (value < 0x20 && value is not ((byte)'\t' or (byte)'\n' or (byte)'\r' or 0x0C or 0x1B))
                return false;
        }

        return true;
    }

    private static bool AnyAt(ReadOnlySpan<byte> start, int offset, string[] choices)
    {
        foreach (var choice in choices)
        {
            if (At(start, offset, choice))
                return true;
        }

        return false;
    }

    private static bool At(ReadOnlySpan<byte> start, int offset, string ascii) =>
        start.Length >= offset + ascii.Length && start.Slice(offset, ascii.Length).SequenceEqual(Encoding.ASCII.GetBytes(ascii));
}
