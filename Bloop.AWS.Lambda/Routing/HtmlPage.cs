using System.Net;
using System.Text.Encodings.Web;

namespace Bloop.AWS.Lambda.Routing;

// A page the service serves itself, to a browser that came by a link or a form. It runs no
// script and loads nothing: its style is its own, its forms post back to the service, no
// other page may frame it, it is never cached, and it tells no other site where its
// visitor came from, since the address of such a page is often the permission to see it.
public static class HtmlPage
{
    public const string ContentType = "text/html; charset=utf-8";

    public const string ContentSecurityPolicy =
        "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'";

    // Title is encoded here. Style and body are the caller's own markup, in which anything
    // a person wrote has been through Encode.
    public static ApiResult Render(HttpStatusCode status, string language, string title, string style, string body) =>
        ApiResult.Content(
                status, ContentType,
                $"""
                <!DOCTYPE html>
                <html lang="{Encode(language)}">
                <head>
                <meta charset="utf-8">
                <meta name="viewport" content="width=device-width, initial-scale=1">
                <meta name="color-scheme" content="light dark">
                <meta name="robots" content="noindex">
                <title>{Encode(title)}</title>
                <style>{style}</style>
                </head>
                <body>
                {body}
                </body>
                </html>
                """)
            .WithHeader("Cache-Control", "no-store")
            .WithHeader("Referrer-Policy", "no-referrer")
            .WithHeader("X-Content-Type-Options", "nosniff")
            .WithHeader("X-Frame-Options", "DENY")
            .WithHeader("Content-Security-Policy", ContentSecurityPolicy);

    public static string Encode(string? value) => HtmlEncoder.Default.Encode(value ?? "");
}
