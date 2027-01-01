using Bloop.Files;
using Xunit;

namespace Bloop.Tests;

public class FileScanLabelTests
{
    private static readonly FileScanLabel Label = new();

    [Theory]
    [InlineData("NO_THREATS_FOUND", FileScanVerdict.Clean)]
    [InlineData("THREATS_FOUND", FileScanVerdict.Harmful)]
    [InlineData("UNSUPPORTED", FileScanVerdict.Unchecked)]
    [InlineData("ACCESS_DENIED", FileScanVerdict.Unchecked)]
    [InlineData("FAILED", FileScanVerdict.Unchecked)]
    [InlineData("", FileScanVerdict.Unchecked)]
    public void ALabelledFile_IsWhatItsLabelSays(string value, FileScanVerdict verdict)
    {
        var tags = new Dictionary<string, string> { ["GuardDutyMalwareScanStatus"] = value, ["other"] = "NO_THREATS_FOUND" };

        Assert.Equal(verdict, Label.Read(tags));
    }

    [Fact]
    public void AFileWithoutTheLabel_HasNotBeenScannedYet()
    {
        Assert.Equal(FileScanVerdict.Pending, Label.Read(new Dictionary<string, string>()));
        Assert.Equal(FileScanVerdict.Pending, Label.Read(new Dictionary<string, string> { ["other"] = "NO_THREATS_FOUND" }));
    }

    [Fact]
    public void AnotherScansLabel_IsReadByItsOwnNames()
    {
        var label = new FileScanLabel("scan", "ok", "bad");

        Assert.Equal(FileScanVerdict.Clean, label.Read(new Dictionary<string, string> { ["scan"] = "ok" }));
        Assert.Equal(FileScanVerdict.Harmful, label.Read(new Dictionary<string, string> { ["scan"] = "bad" }));
        Assert.False(new FileScanLabel(Tag: "").IsValid);
        Assert.True(label.IsValid);
    }
}
