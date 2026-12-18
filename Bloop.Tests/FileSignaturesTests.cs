using Bloop.Files;
using System.Text;
using Xunit;

namespace Bloop.Tests;

public class FileSignaturesTests
{
    private const string Docx = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";

    private const string Xlsx = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    private static readonly byte[] Zip = [0x50, 0x4B, 0x03, 0x04, 0x14, 0x00];

    private static readonly byte[] Ole = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0x00];

    private static readonly byte[] Program = [0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00, 0x00, 0x00];

    private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);

    private static byte[] Box(string type, string brand) => [0, 0, 0, 0x18, .. Ascii(type), .. Ascii(brand), 0, 0, 0, 0];

    public static TheoryData<string, byte[]> Genuine => new()
    {
        { "image/jpeg", [0xFF, 0xD8, 0xFF, 0xE0, 0x00] },
        { "image/png", [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00] },
        { "image/gif", Ascii("GIF89a....") },
        { "image/webp", [.. Ascii("RIFF"), 1, 2, 3, 4, .. Ascii("WEBPVP8 ")] },
        { "image/heic", Box("ftyp", "heic") },
        { "video/mp4", Box("ftyp", "isom") },
        { "video/quicktime", Box("ftyp", "qt  ") },
        { "video/quicktime", Box("moov", "....") },
        { "video/webm", [0x1A, 0x45, 0xDF, 0xA3, 0x01] },
        { "application/pdf", Ascii("%PDF-1.7\n%....") },
        { "application/pdf", [0xEF, 0xBB, 0xBF, .. Ascii("\n%PDF-1.4")] },
        { "application/msword", Ole },
        { "application/vnd.ms-excel", Ole },
        { Docx, Zip },
        { Xlsx, Zip },
        { "text/plain", Encoding.UTF8.GetBytes("Notes — with a dash\r\n\tand a tab") },
        { "text/plain", [0xFF, 0xFE, (byte)'a', 0x00] },
        { "text/plain", [(byte)'c', (byte)'a', (byte)'f', 0xE9] },
        { "text/markdown", Ascii("# Heading\n") },
        { "application/json", Ascii("{\"a\":1}") },
        { "application/xml", Ascii("<?xml version=\"1.0\"?><a/>") },
        { "message/rfc822", Ascii("From: a@example.test\r\nSubject: Hello\r\n\r\nBody") },
        { "text/plain", [0x1B, (byte)'[', (byte)'3', (byte)'1', (byte)'m', (byte)'x'] },
    };

    [Theory]
    [MemberData(nameof(Genuine))]
    public void AFile_ThatStartsAsItsTypeDoes_Matches(string contentType, byte[] start)
    {
        Assert.True(FileSignatures.IsKnown(contentType));
        Assert.True(FileSignatures.Matches(contentType, start));
    }

    [Theory]
    [InlineData("image/jpeg")]
    [InlineData("image/png")]
    [InlineData("image/heic")]
    [InlineData("video/mp4")]
    [InlineData("video/webm")]
    [InlineData("application/pdf")]
    [InlineData("application/msword")]
    [InlineData(Docx)]
    [InlineData(Xlsx)]
    [InlineData("text/plain")]
    [InlineData("application/json")]
    [InlineData("message/rfc822")]
    public void AProgram_RenamedToPassAsAnotherKind_DoesNotMatch(string contentType) =>
        Assert.False(FileSignatures.Matches(contentType, Program));

    [Fact]
    public void AnEmptyFile_MatchesNothing()
    {
        Assert.False(FileSignatures.Matches("text/plain", []));
        Assert.False(FileSignatures.Matches("application/pdf", []));
    }

    [Fact]
    public void APicture_IsNotAMovie_AndAMovieIsNotAHeicPicture()
    {
        Assert.False(FileSignatures.Matches("video/mp4", [0xFF, 0xD8, 0xFF, 0xE0, 0, 0, 0, 0, 0, 0, 0, 0]));
        Assert.False(FileSignatures.Matches("image/heic", Box("ftyp", "isom")));
    }

    [Theory]
    [InlineData("application/zip")]
    [InlineData("application/x-msdownload")]
    [InlineData("image/svg+xml")]
    [InlineData("application/octet-stream")]
    public void TypesNotKnownHere_AreNotKnown_AndMatchNothing(string contentType)
    {
        Assert.False(FileSignatures.IsKnown(contentType));
        Assert.False(FileSignatures.Matches(contentType, Zip));
    }

    [Fact]
    public void APdfHeader_FarIntoTheFile_IsNotAPdf() =>
        Assert.False(FileSignatures.Matches("application/pdf", [.. new byte[2000].Select(_ => (byte)' '), .. Ascii("%PDF-1.7")]));
}
