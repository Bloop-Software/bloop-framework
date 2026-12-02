using System.Net;

namespace Bloop.WebApi;

public class WebApiException : Exception
{
    public HttpStatusCode StatusCode { get; }

    public WebApiException(string message) : this(HttpStatusCode.BadRequest, message)
    {
    }

    public WebApiException(HttpStatusCode statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }
}
