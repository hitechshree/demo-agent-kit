using System.Net;
using System.Text.RegularExpressions;

namespace DemoAgent.Gateway.Pages;

/// <summary>
/// GET /d/{tenant-slug}/{token} (06-frontend.md 1.1): a standalone page that opens the widget full-screen for a share
/// link. The token is only checked for shape here; Core.Api validates it when the session starts. The page is never
/// cached or indexed and sends no Referer, so the token does not leak to other sites.
/// </summary>
public static partial class LinkPage
{
    public const string ContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; " +
        "media-src 'self' blob:; connect-src 'self' https: wss:; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";

    public static IEndpointConventionBuilder MapLinkPage(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapGet("/d/{slug}/{token}", (string slug, string token, HttpContext http) =>
        {
            Secure(http.Response);
            return SlugPattern().IsMatch(slug) && TokenPattern().IsMatch(token)
                ? Results.Content(Page(slug, token), "text/html; charset=utf-8")
                : Results.Content(NotFoundPage, "text/html; charset=utf-8", statusCode: StatusCodes.Status404NotFound);
        }).AllowAnonymous();

    public static string Page(string slug, string token) => $"""
        <!DOCTYPE html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <meta name="robots" content="noindex, nofollow">
        <title>Live product demo</title>
        </head>
        <body>
        <noscript>This live demo needs JavaScript.</noscript>
        <script src="/widget/v1/widget.js" async data-mode="fullscreen" data-open="true"
                data-tenant="{WebUtility.HtmlEncode(slug)}" data-link-token="{WebUtility.HtmlEncode(token)}"></script>
        </body>
        </html>
        """;

    private const string NotFoundPage = """
        <!DOCTYPE html>
        <html lang="en"><head><meta charset="utf-8"><meta name="robots" content="noindex, nofollow">
        <title>Link not found</title></head>
        <body><p>This demo link is not valid. Ask the sender for a new one.</p></body></html>
        """;

    private static void Secure(HttpResponse response)
    {
        var headers = response.Headers;
        headers.CacheControl = "no-store";
        headers.ContentSecurityPolicy = ContentSecurityPolicy;
        headers["Referrer-Policy"] = "no-referrer";
        headers.XContentTypeOptions = "nosniff";
        headers["X-Robots-Tag"] = "noindex, nofollow";
        headers["Permissions-Policy"] = "microphone=(self), camera=(), geolocation=()";
    }

    [GeneratedRegex("^[a-z0-9-]{3,40}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex SlugPattern();

    /// <summary>32 random bytes in base64url without padding (LinkEndpoints in Core.Api).</summary>
    [GeneratedRegex("^[A-Za-z0-9_-]{43}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();
}
