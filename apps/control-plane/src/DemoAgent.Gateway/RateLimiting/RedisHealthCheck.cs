using Microsoft.Extensions.Diagnostics.HealthChecks;
using StackExchange.Redis;

namespace DemoAgent.Gateway.RateLimiting;

/// <summary>Ready only when Redis answers: without it the shared rate limits are not enforced.</summary>
public sealed class RedisHealthCheck(IConnectionMultiplexer redis) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await redis.GetDatabase().PingAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
            return HealthCheckResult.Healthy();
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            return HealthCheckResult.Unhealthy("Redis unreachable.");
        }
    }
}
