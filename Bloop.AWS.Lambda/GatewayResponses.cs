using Bloop.WebApi;
using Amazon.Lambda.APIGatewayEvents;
using System.Net;
using System.Text.Json;

namespace Bloop.AWS.Lambda;

internal static class GatewayResponses
{
    public const string JsonContentType = "application/json";

    // A null for a non-nullable member, or a missing required constructor parameter, is
    // rejected while reading, so handlers receive bodies that match their declared shape.
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    public static APIGatewayHttpApiV2ProxyResponse Error(HttpStatusCode statusCode, string detail, string? code = null) =>
        new()
        {
            StatusCode = (int)statusCode,
            Headers = new Dictionary<string, string> { ["Content-Type"] = JsonContentType },
            Body = Serialize(new { detail, code = code ?? ErrorCodes.For(statusCode) }),
        };

    public static string Serialize(object? value) =>
        value == null
            ? "null"
            : JsonSerializer.Serialize(value, value.GetType(), JsonOptions);
}
