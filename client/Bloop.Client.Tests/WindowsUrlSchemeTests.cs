using Bloop.Client.Desktop;
using Xunit;

namespace Bloop.Client.Tests;

public class WindowsUrlSchemeTests
{
    [Fact]
    public void TheSchemeOpensTheAppWithTheLink()
    {
        var entries = WindowsUrlScheme.Entries("synchrone", "Synchrone", @"C:\Users\dee\AppData\Local\Synchrone\Synchrone.exe");

        Assert.Equal(
            [
                (@"Software\Classes\synchrone", "", "URL:Synchrone"),
                (@"Software\Classes\synchrone", "URL Protocol", ""),
                (@"Software\Classes\synchrone\shell\open\command", "", "\"C:\\Users\\dee\\AppData\\Local\\Synchrone\\Synchrone.exe\" \"%1\""),
            ],
            entries);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1app")]
    [InlineData("syn chrone")]
    [InlineData(@"synchrone\shell")]
    public void OnlyAUrlSchemeIsRegistered(string scheme) =>
        Assert.Throws<ArgumentException>(() => WindowsUrlScheme.Entries(scheme, "Synchrone", @"C:\Synchrone.exe"));

    [Fact]
    public void APathThatWouldBreakTheCommand_IsRefused() =>
        Assert.Throws<ArgumentException>(() => WindowsUrlScheme.Entries("synchrone", "Synchrone", "C:\\a\" --evil \"b.exe"));
}
