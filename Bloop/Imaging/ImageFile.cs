using System.Buffers.Binary;

namespace Bloop.Imaging;

public enum ImageFormat
{
    Png,
    Jpeg,
}

public sealed record ImageInfo(ImageFormat Format, int Width, int Height)
{
    public string ContentType => Format == ImageFormat.Png ? "image/png" : "image/jpeg";
}

// Reads just enough of a PNG or JPEG file to say what it is, and takes out what a camera or
// an editor wrote into it besides the picture: where and when it was taken, on what, by whom.
// Nothing is decoded, so the picture itself comes out byte for byte as it went in.
public static class ImageFile
{
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    // The chunks a PNG needs to be drawn as it was meant to look. Text, timestamps, EXIF and
    // anything private to the program that wrote the file are left behind.
    private static readonly HashSet<string> PngChunksKept =
        ["IHDR", "PLTE", "IDAT", "IEND", "tRNS", "gAMA", "cHRM", "sRGB", "iCCP", "sBIT", "pHYs"];

    public static bool TryClean(ReadOnlySpan<byte> file, out byte[] cleaned, out ImageInfo info)
    {
        cleaned = [];
        info = null!;

        try
        {
            if (file.StartsWith(PngSignature))
                return TryCleanPng(file, ref cleaned, ref info);

            return file.Length > 3 && file[0] == 0xFF && file[1] == 0xD8 && TryCleanJpeg(file, ref cleaned, ref info);
        }
        catch (ArgumentOutOfRangeException)
        {
            // A length inside the file pointed past its end.
            return false;
        }
    }

    // Which way up a camera says its JPEG is to be shown, as EXIF numbers it: 1 is as stored,
    // 2 to 8 are the mirrored and turned ways. Cleaning takes this note out with the rest of
    // what the camera wrote, so whoever sends a picture turns it the right way up first.
    public static int Orientation(ReadOnlySpan<byte> file)
    {
        try
        {
            return file.Length > 3 && file[0] == 0xFF && file[1] == 0xD8 ? JpegOrientation(file) : 1;
        }
        catch (ArgumentOutOfRangeException)
        {
            return 1;
        }
    }

    private static int JpegOrientation(ReadOnlySpan<byte> file)
    {
        var position = 2;

        while (position + 4 <= file.Length && file[position] == 0xFF && file[position + 1] != 0xDA)
        {
            var segment = file.Slice(position, 2 + BinaryPrimitives.ReadUInt16BigEndian(file[(position + 2)..]));

            if (file[position + 1] == 0xE1 && segment[4..].StartsWith("Exif\0\0"u8))
                return ExifOrientation(segment[10..]);

            position += segment.Length;
        }

        return 1;
    }

    private static int ExifOrientation(ReadOnlySpan<byte> tiff)
    {
        var littleEndian = tiff.StartsWith("II"u8);
        if (!littleEndian && !tiff.StartsWith("MM"u8))
            return 1;

        ushort Short(ReadOnlySpan<byte> at) =>
            littleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(at) : BinaryPrimitives.ReadUInt16BigEndian(at);

        var directory = littleEndian
            ? BinaryPrimitives.ReadUInt32LittleEndian(tiff[4..])
            : BinaryPrimitives.ReadUInt32BigEndian(tiff[4..]);
        if (directory > int.MaxValue)
            return 1;

        var entries = tiff[(int)directory..];
        var count = Short(entries);

        for (var index = 0; index < count; index++)
        {
            var entry = entries.Slice(2 + (index * 12), 12);
            if (Short(entry) == 0x0112)
                return Short(entry[8..]) is >= 1 and <= 8 and var orientation ? orientation : 1;
        }

        return 1;
    }

    private static bool TryCleanPng(ReadOnlySpan<byte> file, ref byte[] cleaned, ref ImageInfo info)
    {
        var output = new MemoryStream(file.Length);
        output.Write(PngSignature);
        var position = PngSignature.Length;
        ImageInfo? read = null;
        var ended = false;

        while (!ended && position + 12 <= file.Length)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(file[position..]);
            if (length > int.MaxValue)
                return false;

            var chunk = file.Slice(position, 12 + (int)length);
            var type = System.Text.Encoding.ASCII.GetString(chunk.Slice(4, 4));

            if (read == null)
            {
                if (type != "IHDR" || length < 8)
                    return false;

                read = new ImageInfo(
                    ImageFormat.Png,
                    (int)Math.Min(int.MaxValue, BinaryPrimitives.ReadUInt32BigEndian(chunk[8..])),
                    (int)Math.Min(int.MaxValue, BinaryPrimitives.ReadUInt32BigEndian(chunk[12..])));
            }

            if (PngChunksKept.Contains(type))
                output.Write(chunk);

            ended = type == "IEND";
            position += chunk.Length;
        }

        if (read == null || !ended)
            return false;

        cleaned = output.ToArray();
        info = read;
        return true;
    }

    private static bool TryCleanJpeg(ReadOnlySpan<byte> file, ref byte[] cleaned, ref ImageInfo info)
    {
        var output = new MemoryStream(file.Length);
        output.Write(file[..2]);
        var position = 2;
        ImageInfo? read = null;

        while (position + 4 <= file.Length)
        {
            if (file[position] != 0xFF)
                return false;

            var marker = file[position + 1];
            if (marker == 0xFF)
            {
                // Padding before a marker.
                position++;
                continue;
            }

            var segment = file.Slice(position, 2 + BinaryPrimitives.ReadUInt16BigEndian(file[(position + 2)..]));

            if (marker == 0xDA)
            {
                // The picture's own data runs from here to the end of the file.
                if (read == null)
                    return false;

                output.Write(file[position..]);
                cleaned = output.ToArray();
                info = read;
                return true;
            }

            if (IsJpegFrame(marker) && segment.Length >= 9)
            {
                read = new ImageInfo(
                    ImageFormat.Jpeg,
                    BinaryPrimitives.ReadUInt16BigEndian(segment[7..]),
                    BinaryPrimitives.ReadUInt16BigEndian(segment[5..]));
            }

            if (IsJpegSegmentKept(marker, segment[4..]))
                output.Write(segment);

            position += segment.Length;
        }

        return false;
    }

    private static bool IsJpegFrame(byte marker) =>
        marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC);

    // Of what applications add, only what changes how the colours come out is kept: the JFIF
    // header, a colour profile, and Adobe's note of how the colours were stored.
    private static bool IsJpegSegmentKept(byte marker, ReadOnlySpan<byte> content) =>
        marker switch
        {
            0xFE => false,
            0xE0 => true,
            0xE2 => content.StartsWith("ICC_PROFILE\0"u8),
            0xEE => content.StartsWith("Adobe"u8),
            >= 0xE1 and <= 0xEF => false,
            _ => true,
        };
}
