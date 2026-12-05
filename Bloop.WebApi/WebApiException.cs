using System.Net;

namespace Bloop.WebApi;

// An answer for the caller rather than a fault. Code is stable and is what clients turn
// into text in the user's language; the message is English detail for logs and for
// clients that do not know the code yet.
public class WebApiException : Exception
{
    public HttpStatusCode StatusCode { get; }

    public string Code { get; }

    public WebApiException(string message) : this(HttpStatusCode.BadRequest, message)
    {
    }

    public WebApiException(HttpStatusCode statusCode, string message) : this(statusCode, ErrorCodes.For(statusCode), message)
    {
    }

    public WebApiException(string code, string message) : this(HttpStatusCode.BadRequest, code, message)
    {
    }

    public WebApiException(HttpStatusCode statusCode, string code, string message) : base(message)
    {
        StatusCode = statusCode;
        Code = code;
    }
}

public static class ErrorCodes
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
