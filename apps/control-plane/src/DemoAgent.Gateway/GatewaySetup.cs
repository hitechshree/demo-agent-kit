using DemoAgent.Shared.Redis;
using System.Net;
using System.Security.Cryptography;
using DemoAgent.Gateway.Pages;
using DemoAgent.Gateway.RateLimiting;
using DemoAgent.Gateway.Routing;
using DemoAgent.Gateway.Widget;
using DemoAgent.Shared.Auth;
using DemoAgent.Shared.Hosting;
using DemoAgent.Shared.Http;
using DemoAgent.Shared.Security;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using StackExchange.Redis;
using Yarp.ReverseProxy.Transforms;

namespace DemoAgent.Gateway;

/// <summary>Service registration and pipeline of the Gateway, shared by Program and the tests (ADR 0013).</summary>
public static class GatewaySetup
{
    /// <summary>GATEWAY_TRUSTED_PROXIES value for "clients connect directly".</summary>
    public const string NoProxies = "none";

    public static IServiceCollection AddGateway(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var options = configuration.Get<GatewayOptions>() ?? new GatewayOptions();
        var development = DeploymentEnvironment.IsDevelopmentLike(configuration);
        services.Configure<GatewayOptions>(configuration);
        var health = services.AddDemoAgentHealth();
        services.AddDemoAgentProblemShape();
        services.AddDemoAgentJwt(configuration);
        services.AddAuthorizationBuilder().AddPolicy(GatewayRoutes.SignedInPolicy, p => p.RequireAuthenticatedUser()
            .RequireAssertion(c => Guid.TryParse(c.User.FindFirst(JwtSetup.TenantClaim)?.Value, out var t) && t != Guid.Empty));
        services.AddReverseProxy().LoadFromMemory(GatewayRoutes.Routes(), GatewayRoutes.Clusters(options))
            .AddTransforms(context =>
            {
                // Services trust X-Forwarded-* from the Gateway, so the Gateway replaces whatever the client sent.
                context.UseDefaultForwarders = false;
                context.AddXForwarded(ForwardedTransformActions.Set);
                context.AddRequestHeaderRemove("Forwarded");
            });
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(new IpHasher(IpHashKey(options, development)));
        AddLimiter(services, health, options, development);
        services.AddSingleton<RateLimitGate>();
        if (!development && string.IsNullOrWhiteSpace(options.TrustedProxies))
        {
            throw new InvalidOperationException(
                "GATEWAY_TRUSTED_PROXIES is required outside local, dev and test: the load balancer's CIDRs, or 'none' when "
                + "clients connect directly (otherwise every visitor shares the load balancer's rate-limit bucket).");
        }

        services.Configure<ForwardedHeadersOptions>(o => ConfigureForwarding(o, options.TrustedProxies));
        return services;
    }

    public static WebApplication UseGateway(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.UseForwardedHeaders();
        app.UseExceptionHandler();
        app.UseStatusCodePages();
        app.Use(LimitBody);
        app.UseMiddleware<RateLimitMiddleware>(RateLimitMiddleware.Stage.Client);
        app.UseMiddleware<WidgetSessionMiddleware>();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseMiddleware<RateLimitMiddleware>(RateLimitMiddleware.Stage.Route);
        app.MapDemoAgentHealth();
        app.MapLinkPage();
        app.MapReverseProxy();
        return app;
    }

    /// <summary>Small body limits on the anonymous entry points (Kestrel's default is 30 MB).</summary>
    private static Task LimitBody(HttpContext http, RequestDelegate next)
    {
        if (GatewayPaths.MaxBodyBytes(http.Request.Path) is { } max
            && http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature)
        {
            feature.MaxRequestBodySize = max;
        }

        return next(http);
    }

    /// <summary>
    /// Only the listed networks may set X-Forwarded-For; by default none (the Gateway faces the internet). ASP.NET
    /// trusts every caller when both lists are empty, so with no trusted proxy the headers are not read at all.
    /// </summary>
    public static void ConfigureForwarding(ForwardedHeadersOptions options, string? trustedProxies)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
        foreach (var cidr in (trustedProxies ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!cidr.Equals(NoProxies, StringComparison.OrdinalIgnoreCase))
            {
                options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(cidr));
            }
        }

        options.ForwardedHeaders = options.KnownIPNetworks.Count == 0
            ? ForwardedHeaders.None
            : ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    }

    private static void AddLimiter(IServiceCollection services, IHealthChecksBuilder health, GatewayOptions options,
        bool development)
    {
        if (!string.IsNullOrWhiteSpace(options.RedisUrl))
        {
            var redisOptions = RedisUrl.Parse(options.RedisUrl);
            services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(redisOptions));
            services.AddSingleton<ISlidingWindowLimiter, RedisSlidingWindowLimiter>();
            health.AddCheck<RedisHealthCheck>("redis", tags: [ServiceHosting.ReadyTag]);
            return;
        }

        if (!development)
        {
            throw new InvalidOperationException("REDIS_URL is required outside local, dev and test (shared rate limits).");
        }

        services.AddSingleton<ISlidingWindowLimiter, InMemorySlidingWindowLimiter>();
    }

    private static string IpHashKey(GatewayOptions options, bool development) =>
        !string.IsNullOrEmpty(options.IpHashKey) ? options.IpHashKey
        : development ? Convert.ToHexString(RandomNumberGenerator.GetBytes(32))
        : throw new InvalidOperationException("IP_HASH_KEY is required outside local, dev and test.");
}
