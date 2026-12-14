using System.Buffers.Binary;
using System.Text;
using Bloop.Imaging;
using Xunit;

namespace Bloop.Tests;

public class ImageFileTests
{
    [Fact]
    public void Png_IsRecognised_AndLosesItsTextAndExif_ButNotItsPicture()
    {
        var picture = PngChunk("IDAT", [1, 2, 3, 4]);
        var file = Concat(
            PngSignature, PngHeader(64, 48), PngChunk("tEXt", Encoding.ASCII.GetBytes("Author\0Someone")),
            PngChunk("eXIf", [9, 9, 9]), PngChunk("gAMA", [0, 0, 177, 143]), picture, PngChunk("IEND", []));

        Assert.True(ImageFile.TryClean(file, out var cleaned, out var info));

        Assert.Equal(new ImageInfo(ImageFormat.Png, 64, 48), info);
        Assert.Equal("image/png", info.ContentType);
        Assert.Equal(Concat(PngSignature, PngHeader(64, 48), PngChunk("gAMA", [0, 0, 177, 143]), picture, PngChunk("IEND", [])), cleaned);
    }

    [Fact]
    public void Jpeg_IsRecognised_AndLosesWhatTheCameraWrote_ButNotItsPictureOrColours()
    {
        byte[] start = [0xFF, 0xD8];
        var jfif = JpegSegment(0xE0, "JFIF\0"u8.ToArray());
        var profile = JpegSegment(0xE2, "ICC_PROFILE\0abc"u8.ToArray());
        var frame = JpegSegment(0xC0, [8, 0, 48, 0, 64, 3]);
        byte[] picture = [0xFF, 0xDA, 0, 2, 7, 7, 0xFF, 0xE1, 7, 0xFF, 0xD9];
        var file = Concat(
            start, jfif, JpegSegment(0xE1, "Exif\0\0where it was taken"u8.ToArray()), profile,
            JpegSegment(0xED, "Photoshop"u8.ToArray()), JpegSegment(0xFE, "a comment"u8.ToArray()), frame, picture);

        Assert.True(ImageFile.TryClean(file, out var cleaned, out var info));

        Assert.Equal(new ImageInfo(ImageFormat.Jpeg, 64, 48), info);
        Assert.Equal("image/jpeg", info.ContentType);
        Assert.Equal(Concat(start, jfif, profile, frame, picture), cleaned);
    }

    [Theory]
    [InlineData("")]
    [InlineData("GIF89a and then some")]
    [InlineData("<svg xmlns=\"http://www.w3.org/2000/svg\"/>")]
    public void AnythingElse_IsNotAPicture(string content) =>
        Assert.False(ImageFile.TryClean(Encoding.ASCII.GetBytes(content), out _, out _));

    [Fact]
    public void AFileCutShort_OrWithALengthPastItsEnd_IsNotAPicture()
    {
        var png = Concat(PngSignature, PngHeader(8, 8), PngChunk("IDAT", [1, 2, 3]));
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE1, 0x40, 0x00, 1, 2, 3];
        byte[] headless = [0xFF, 0xD8, 0xFF, 0xDA, 0, 2, 1, 0xFF, 0xD9];

        Assert.False(ImageFile.TryClean(png, out _, out _));
        Assert.False(ImageFile.TryClean(png.AsSpan(0, png.Length - 6), out _, out _));
        Assert.False(ImageFile.TryClean(jpeg, out _, out _));
        Assert.False(ImageFile.TryClean(headless, out _, out _));
    }

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    [Theory]
    [InlineData(true, 6)]
    [InlineData(false, 8)]
    [InlineData(true, 1)]
    [InlineData(false, 3)]
    public void Orientation_IsReadFromWhatTheCameraWrote_WhicheverWayItsNumbersRun(bool littleEndian, int orientation)
    {
        byte[] exif = littleEndian
            ? [.. "Exif\0\0II"u8, 42, 0, 8, 0, 0, 0, 2, 0, 0x0F, 0x01, 2, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0x12, 0x01, 3, 0, 1, 0, 0, 0, (byte)orientation, 0, 0, 0]
            : [.. "Exif\0\0MM"u8, 0, 42, 0, 0, 0, 8, 0, 2, 0x01, 0x0F, 0, 2, 0, 0, 0, 1, 0, 0, 0, 0, 0x01, 0x12, 0, 3, 0, 0, 0, 1, 0, (byte)orientation, 0, 0];
        var file = Concat(
            [0xFF, 0xD8], JpegSegment(0xE0, "JFIF\0"u8.ToArray()), JpegSegment(0xE1, exif),
            JpegSegment(0xC0, [8, 0, 48, 0, 64, 3]), [0xFF, 0xDA, 0, 2, 7, 0xFF, 0xD9]);

        Assert.Equal(orientation, ImageFile.Orientation(file));
    }

    [Fact]
    public void Orientation_IsAsStored_WhereNothingSaysOtherwise()
    {
        byte[] start = [0xFF, 0xD8];
        var frame = JpegSegment(0xC0, [8, 0, 48, 0, 64, 3]);
        byte[] picture = [0xFF, 0xDA, 0, 2, 7, 0xFF, 0xD9];

        Assert.Equal(1, ImageFile.Orientation(Concat(start, frame, picture)));
        Assert.Equal(1, ImageFile.Orientation(Concat(start, JpegSegment(0xE1, "Exif\0\0II*\0\u00ff\u00ff\u00ff\u007f"u8.ToArray()), frame, picture)));
        Assert.Equal(1, ImageFile.Orientation(Concat(start, JpegSegment(0xE1, "Exif\0\0XX"u8.ToArray()), frame, picture)));
        Assert.Equal(1, ImageFile.Orientation(Concat(start, [0xFF, 0xE1, 0xFF, 0xFF, 1, 2])));
        Assert.Equal(1, ImageFile.Orientation(Concat(PngSignature, PngHeader(1, 1), PngChunk("IEND", []))));
        Assert.Equal(1, ImageFile.Orientation([]));
    }

    private static byte[] PngHeader(uint width, uint height)
    {
        var data = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(data, width);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(4), height);
        return PngChunk("IHDR", data);
    }

    private static byte[] PngChunk(string type, byte[] data)
    {
        var chunk = new byte[12 + data.Length];
        BinaryPrimitives.WriteUInt32BigEndian(chunk, (uint)data.Length);
        Encoding.ASCII.GetBytes(type, chunk.AsSpan(4));
        data.CopyTo(chunk, 8);
        return chunk;
    }

    private static byte[] JpegSegment(byte marker, byte[] content)
    {
        var segment = new byte[4 + content.Length];
        segment[0] = 0xFF;
        segment[1] = marker;
        BinaryPrimitives.WriteUInt16BigEndian(segment.AsSpan(2), (ushort)(content.Length + 2));
        content.CopyTo(segment, 4);
        return segment;
    }

    private static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();
}
