using Microsoft.Extensions.Diagnostics.HealthChecks;
using RabbitMQ.Client.Exceptions;

namespace DemoAgent.Shared.Messaging;

/// <summary>Ready only when the RabbitMQ connection is open (or can be opened).</summary>
public sealed class RabbitMqHealthCheck(RabbitMqConnection connection) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            var conn = await connection.GetAsync(cancellationToken).ConfigureAwait(false);
            return conn.IsOpen ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("RabbitMQ connection closed.");
        }
        catch (Exception ex) when (ex is BrokerUnreachableException or OperationInterruptedException or TimeoutException)
        {
            return HealthCheckResult.Unhealthy("RabbitMQ unreachable.");
        }
    }
}
