using DemoAgent.Shared.Integrations;
using Microsoft.Extensions.Options;

namespace DemoAgent.Integrations.OAuth;

/// <summary>
/// <c>GET /v1/hooks/oauth/{type}/callback</c>: anonymous (the Gateway routes /v1/hooks/** here without a JWT; the
/// single-use state authenticates the call). Always answers with a redirect to the fixed admin console page, never
/// to a URL from the request, and never echoes the code or state.
/// </summary>
public static class OAuthCallbackEndpoint
{
    public const string Path = "/v1/hooks/oauth/{type}/callback";

    public static IEndpointRouteBuilder MapOAuthCallback(this IEndpointRouteBuilder app)
    {
        app.MapGet(Path, HandleAsync);
        return app;
    }

    private static async Task<IResult> HandleAsync(string type, HttpRequest request, OAuthInstallService installs,
        IOptions<IntegrationsOptions> options, CancellationToken ct)
    {
        request.HttpContext.Response.Headers["Referrer-Policy"] = "no-referrer";
        var query = request.Query;
        var outcome = await installs.CompleteAsync(type, query["code"], query["state"], query["error"], query["accounts-server"], ct)
            .ConfigureAwait(false);
        var known = OAuthProviders.OAuthTypes.Contains(type) ? type : "unknown";
        var target = $"{options.Value.AdminConsoleUrl.TrimEnd('/')}/settings/integrations?integration={known}&result="
            + outcome.ToString().ToLowerInvariant();
        return Results.Redirect(target);
    }
}
