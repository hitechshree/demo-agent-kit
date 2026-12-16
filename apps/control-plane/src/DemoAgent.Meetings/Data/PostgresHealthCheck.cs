using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;

namespace DemoAgent.Meetings.Data;

/// <summary>Ready only when the app connection answers.</summary>
public sealed class PostgresHealthCheck(MeetingsDataSources dataSources) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var cmd = dataSources.App.CreateCommand("SELECT 1");
            await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return HealthCheckResult.Healthy();
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
        {
            return HealthCheckResult.Unhealthy("PostgreSQL unreachable.");
        }
    }
}
