using System.Text.RegularExpressions;
using DemoAgent.Gateway.Http;
using DemoAgent.Gateway.Routing;
using Microsoft.Net.Http.Headers;

namespace DemoAgent.Gateway.Widget;

/// <summary>
/// Widget calls to POST /v1/sessions (03-api.md section 1) and POST /v1/meetings/bots with a widget key (ADR 0034): answers the CORS preflight, requires a well-formed
/// publishable key and the page's Origin, and lets the browser read the response only for that Origin. Which origins a
/// key may be used from is checked by Core.Api against the tenant (ADR 0013): the Gateway holds no database
/// credentials. The Origin header is a browser control; non-browser clients are held back by the rate limits.
/// </summary>
public sealed partial class WidgetSessionMiddleware(RequestDelegate next)
{
    public const string WidgetKeyHeader = "X-Widget-Key";
    private const string PreflightMaxAgeSeconds = "600";

    public async Task InvokeAsync(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        if (!GatewayPaths.IsWidgetEntry(http.Request.Path))
        {
            await next(http).ConfigureAwait(false);
            return;
        }

        var origin = http.Request.Headers.Origin.ToString();
        if (HttpMethods.IsOptions(http.Request.Method))
        {
            if (IsOrigin(origin) && HttpMethods.IsPost(http.Request.Headers.AccessControlRequestMethod.ToString()))
            {
                var headers = http.Response.Headers;
                headers.AccessControlAllowOrigin = origin;
                headers.AccessControlAllowMethods = "POST";
                headers.AccessControlAllowHeaders = "content-type, x-widget-key, x-captcha-token";
                headers.AccessControlMaxAge = PreflightMaxAgeSeconds;
                headers.Vary = HeaderNames.Origin;
            }

            http.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        var key = http.Request.Headers[WidgetKeyHeader].ToString();
        if (HttpMethods.IsPost(http.Request.Method) && key.Length > 0)
        {
            if (!KeyPattern().IsMatch(key))
            {
                await GatewayProblems.WriteAsync(http, StatusCodes.Status401Unauthorized, "unauthorized", "Unauthorized",
                    "Unknown widget key.").ConfigureAwait(false);
                return;
            }

            if (!IsOrigin(origin))
            {
                await GatewayProblems.WriteAsync(http, StatusCodes.Status403Forbidden, "forbidden", "Forbidden",
                    "Widget calls must come from a web page (Origin header).").ConfigureAwait(false);
                return;
            }

            http.Response.OnStarting(() =>
            {
                // Readable by the page only when it needs the answer: a created session or a 429 with Retry-After.
                // Rejected keys, origins and errors stay unreadable.
                var status = http.Response.StatusCode;
                if (status is >= 200 and < 300 or StatusCodes.Status429TooManyRequests)
                {
                    http.Response.Headers.AccessControlAllowOrigin = origin;
                    http.Response.Headers.AccessControlExposeHeaders = HeaderNames.RetryAfter;
                    http.Response.Headers.Append(HeaderNames.Vary, HeaderNames.Origin);
                }

                return Task.CompletedTask;
            });
        }

        await next(http).ConfigureAwait(false);
    }

    /// <summary>A serialized origin: <c>http(s)://host[:port]</c>, no path, query, fragment or user info.</summary>
    public static bool IsOrigin(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
        && string.IsNullOrEmpty(uri.UserInfo)
        && string.Equals(value, uri.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex("^pk_(live|test|local)_[A-Za-z0-9]{16,64}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();
}
