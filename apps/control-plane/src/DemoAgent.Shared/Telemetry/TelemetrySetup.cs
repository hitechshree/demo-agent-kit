using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;

namespace DemoAgent.Shared.Telemetry;

/// <summary>
/// OpenTelemetry metrics for a service's own meters (<c>DemoAgent.*</c>), exported over OTLP to the collector when
/// OTEL_EXPORTER_OTLP_ENDPOINT is set (07-infra-config.md section 4). Without it the instruments still record, so
/// tests can read them with a MeterListener.
/// </summary>
public static class TelemetrySetup
{
    public static IServiceCollection AddDemoAgentTelemetry(this IServiceCollection services, IConfiguration configuration,
        string serviceName)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var endpoint = configuration["OTEL_EXPORTER_OTLP_ENDPOINT"];
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return services;
        }

        services.AddOpenTelemetry()
            .ConfigureResource(r => r.AddService(serviceName))
            .WithMetrics(m => m.AddMeter("DemoAgent.*").AddOtlpExporter(o => o.Endpoint = new Uri(endpoint)));
        return services;
    }
}
