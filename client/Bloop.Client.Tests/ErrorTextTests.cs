using System.Globalization;
using System.Net;
using System.Resources;
using Xunit;

namespace Bloop.Client.Tests;

public class ErrorTextTests
{
    private sealed class AppResources(params (string Name, string Text)[] texts) : ResourceManager
    {
        public override string? GetString(string name, CultureInfo? culture) =>
            texts.FirstOrDefault(t => t.Name == name).Text;
    }

    private static readonly AppResources App = new(
        ("Error_widget_exists", "That widget is already in your collection."),
        ("Error_forbidden", "Only an owner can do that."));

    [Fact]
    public void Describe_CodeTheAppHasATextFor_UsesTheAppsText()
    {
        var ex = new ApiException(HttpStatusCode.Conflict, "Widget already exists", "widget_exists");

        Assert.Equal("That widget is already in your collection.", ErrorText.Describe(ex, App));
    }

    [Fact]
    public void Describe_AppTextForAGenericCode_TakesPrecedenceOverTheLibrarys()
    {
        var ex = new ApiException(HttpStatusCode.Forbidden, "Forbidden", ApiErrorCodes.Forbidden);

        Assert.Equal("Only an owner can do that.", ErrorText.Describe(ex, App));
        Assert.Equal(ClientStrings.Error_forbidden, ErrorText.Describe(ex));
    }

    [Fact]
    public void Describe_ResourcesAreConsultedInTheOrderGiven()
    {
        var first = new AppResources(("Error_widget_exists", "First"));
        var ex = new ApiException(HttpStatusCode.Conflict, "Widget already exists", "widget_exists");

        Assert.Equal("First", ErrorText.Describe(ex, first, App));
        Assert.Equal("That widget is already in your collection.", ErrorText.Describe(ex, new AppResources(), App));
    }

    [Theory]
    [InlineData(ApiErrorCodes.InvalidRequest)]
    [InlineData(ApiErrorCodes.Unauthorized)]
    [InlineData(ApiErrorCodes.Forbidden)]
    [InlineData(ApiErrorCodes.NotFound)]
    [InlineData(ApiErrorCodes.Conflict)]
    [InlineData(ApiErrorCodes.TooManyRequests)]
    [InlineData(ApiErrorCodes.Unavailable)]
    [InlineData(ApiErrorCodes.ServerError)]
    [InlineData(ApiErrorCodes.InvalidResponse)]
    public void Describe_GenericCode_HasATextOfItsOwn(string code)
    {
        var text = ErrorText.Describe(new ApiException(HttpStatusCode.BadRequest, "English detail", code));

        Assert.False(string.IsNullOrWhiteSpace(text));
        Assert.NotEqual("English detail", text);
        Assert.Equal(ClientStrings.ResourceManager.GetString(ErrorText.ResourcePrefix + code), text);
    }

    [Theory]
    [InlineData("calendar_feed_gone")]
    [InlineData(null)]
    [InlineData("")]
    public void Describe_CodeWithoutAText_ShowsTheServersDetail(string? code)
    {
        var ex = new ApiException(HttpStatusCode.BadRequest, "The calendar feed is no longer available", code);

        Assert.Equal("The calendar feed is no longer available", ErrorText.Describe(ex, App));
    }

    [Fact]
    public void Describe_ServerUnreachable_SaysSoInTheUsersLanguage()
    {
        var ex = new HttpRequestException("The server did not respond in time");

        Assert.Equal(ClientStrings.Error_unreachable, ErrorText.Describe(ex, App));
        Assert.Equal("Check your connection.", ErrorText.Describe(ex, new AppResources(("Error_unreachable", "Check your connection."))));
    }

    [Fact]
    public void Describe_AnythingElse_IsAGeneralFailure_NotItsMessage()
    {
        var text = ErrorText.Describe(new InvalidOperationException("Keychain operation failed with status -1"), App);

        Assert.Equal(ClientStrings.Error_unexpected, text);
    }
}
