using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace DemoAgent.Shared.Hosting;

/// <summary>Common wiring every control-plane service uses: health checks at /health/live and /health/ready.</summary>
public static class ServiceHosting
{
    /// <summary>Tag for checks that must pass before the service receives traffic.</summary>
    public const string ReadyTag = "ready";

    /// <summary>Registers health checks. Dependencies add their own checks tagged <see cref="ReadyTag"/>.</summary>
    public static IHealthChecksBuilder AddDemoAgentHealth(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.AddHealthChecks()
            .AddCheck("self", () => HealthCheckResult.Healthy(), tags: [ReadyTag]);
    }

    /// <summary>Maps /health/live (process up) and /health/ready (all ready-tagged checks pass).</summary>
    public static WebApplication MapDemoAgentHealth(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
        app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = c => c.Tags.Contains(ReadyTag) });
        return app;
    }
}
