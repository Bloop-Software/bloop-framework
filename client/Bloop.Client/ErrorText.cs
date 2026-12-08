using System.Net;
using System.Resources;

namespace Bloop.Client;

// The codes every Bloop server uses for errors that have no more specific code, matching
// Bloop.WebApi's ErrorCodes, plus codes the client gives to failures of its own.
public static class ApiErrorCodes
{
    public const string InvalidRequest = "invalid_request";
    public const string Unauthorized = "unauthorized";
    public const string Forbidden = "forbidden";
    public const string NotFound = "not_found";
    public const string MethodNotAllowed = "method_not_allowed";
    public const string Conflict = "conflict";
    public const string TooManyRequests = "too_many_requests";
    public const string Unavailable = "unavailable";
    public const string ServerError = "server_error";

    // The server answered with success, but with nothing this client could use.
    public const string InvalidResponse = "invalid_response";

    // No answer at all, for example while offline.
    public const string Unreachable = "unreachable";

    // Anything else that went wrong.
    public const string Unexpected = "unexpected";

    // The browser refused to open the sign-in window.
    public const string SignInWindowBlocked = "sign_in_window_blocked";

    public static string For(HttpStatusCode statusCode) => statusCode switch
    {
        HttpStatusCode.Unauthorized => Unauthorized,
        HttpStatusCode.Forbidden => Forbidden,
        HttpStatusCode.NotFound => NotFound,
        HttpStatusCode.MethodNotAllowed => MethodNotAllowed,
        HttpStatusCode.Conflict => Conflict,
        HttpStatusCode.TooManyRequests => TooManyRequests,
        HttpStatusCode.ServiceUnavailable => Unavailable,
        >= HttpStatusCode.InternalServerError => ServerError,
        _ => InvalidRequest,
    };
}

// A failure on the device itself that the user can do something about, named by one of
// the codes in ApiErrorCodes. The detail is for logs; ErrorText shows the code's text.
public sealed class ClientFailureException(string code, string detail) : Exception(detail)
{
    public string Code { get; } = code;
}

// Turns a failure into text for the user. An error's code is looked up as a resource named
// Error_<code>, first in the app's resources in the order given, then in the texts this
// library has for the codes in ApiErrorCodes. A server error whose code has no text
// anywhere shows the server's own detail, which is in English.
public static class ErrorText
{
    public const string ResourcePrefix = "Error_";

    public static string Describe(Exception exception, params ReadOnlySpan<ResourceManager> appResources) =>
        exception switch
        {
            ApiException api => Find(api.Code, appResources) ?? api.Message,
            HttpRequestException => Find(ApiErrorCodes.Unreachable, appResources) ?? ClientStrings.Error_unreachable,
            ClientFailureException failure => Find(failure.Code, appResources) ?? ClientStrings.Error_unexpected,
            _ => Find(ApiErrorCodes.Unexpected, appResources) ?? ClientStrings.Error_unexpected,
        };

    public static string? Find(string? code, params ReadOnlySpan<ResourceManager> appResources)
    {
        if (string.IsNullOrEmpty(code))
            return null;

        var name = ResourcePrefix + code;

        foreach (var resources in appResources)
        {
            if (resources.GetString(name) is { } text)
                return text;
        }

        return ClientStrings.ResourceManager.GetString(name, ClientStrings.Culture);
    }
}
