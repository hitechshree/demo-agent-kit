using DemoAgent.Gateway.Routing;
using DemoAgent.Gateway.Widget;
using DemoAgent.Shared.Auth;
using DemoAgent.Shared.Security;
using Microsoft.Extensions.Options;

namespace DemoAgent.Gateway.RateLimiting;

/// <summary>
/// Rate limits of 03-api.md section 2. <see cref="Stage.Client"/> runs before authentication (every caller per
/// address, so floods of bad tokens or page loads are limited too); <see cref="Stage.Route"/> after it: anonymous
/// session creation per address, signed-in API calls per user, inbound webhooks per known provider.
/// </summary>
public sealed class RateLimitMiddleware(RequestDelegate next, RateLimitGate gate, IOptions<GatewayOptions> options,
    IpHasher ipHasher, RateLimitMiddleware.Stage stage)
{
    public enum Stage
    {
        Client,
        Route,
    }

    public async Task InvokeAsync(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        var policy = stage == Stage.Client ? SelectClient(http, options.Value, ipHasher) : Select(http, options.Value, ipHasher);
        if (policy is null || await gate.AllowAsync(http, policy).ConfigureAwait(false))
        {
            await next(http).ConfigureAwait(false);
        }
    }

    /// <summary>The per-address policy for every request except health probes.</summary>
    public static RatePolicy? SelectClient(HttpContext http, GatewayOptions options, IpHasher ipHasher)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(ipHasher);
        return http.Request.Path.StartsWithSegments("/health", StringComparison.OrdinalIgnoreCase)
            ? null
            : new RatePolicy("client", "client:" + Client(http, ipHasher), options.ClientRateLimitPerMinute, TimeSpan.FromMinutes(1));
    }

    /// <summary>The route policy for a request, or null when it is not limited here.</summary>
    public static RatePolicy? Select(HttpContext http, GatewayOptions options, IpHasher ipHasher)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(ipHasher);
        var path = http.Request.Path;
        if (HttpMethods.IsPost(http.Request.Method) && GatewayPaths.IsSessions(path))
        {
            return new RatePolicy("sessions", "sessions:" + Client(http, ipHasher), options.WidgetRateLimitPerHour,
                TimeSpan.FromHours(1));
        }

        if (HttpMethods.IsPost(http.Request.Method) && GatewayPaths.IsMeetingBots(path)
            && http.Request.Headers.ContainsKey(WidgetSessionMiddleware.WidgetKeyHeader))
        {
            return new RatePolicy("widget-meetings", "widget-meetings:" + Client(http, ipHasher), options.WidgetMeetingRateLimitPerDay,
                TimeSpan.FromDays(1));
        }

        if (path.StartsWithSegments(GatewayPaths.Hooks, StringComparison.OrdinalIgnoreCase, out var rest))
        {
            var provider = rest.Value?.Trim('/').Split('/')[0].ToLowerInvariant() ?? string.Empty;
            provider = options.WebhookProviderSet.Contains(provider) ? provider : "other";
            return new RatePolicy("webhooks", "hooks:" + provider, options.WebhookRateLimitPerSecond, TimeSpan.FromSeconds(1));
        }

        if (path.StartsWithSegments("/v1", StringComparison.OrdinalIgnoreCase) && http.User.Identity?.IsAuthenticated == true
            && http.User.FindFirst(JwtSetup.SubjectClaim)?.Value is { Length: > 0 } subject)
        {
            var tenant = http.User.FindFirst(JwtSetup.TenantClaim)?.Value ?? "none";
            return new RatePolicy("admin", $"admin:{tenant}:{subject}", options.AdminRateLimitPerMinute, TimeSpan.FromMinutes(1));
        }

        return null;
    }

    private static string Client(HttpContext http, IpHasher ipHasher) => ipHasher.Hash(http.Connection.RemoteIpAddress) ?? "unknown";
}
