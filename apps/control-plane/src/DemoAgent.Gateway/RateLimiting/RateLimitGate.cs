using System.Globalization;
using DemoAgent.Gateway.Http;

namespace DemoAgent.Gateway.RateLimiting;

/// <summary>
/// Applies one policy: 429 with <c>Retry-After</c> when over the limit. When the shared limiter fails, the gate
/// falls back to a per-instance window for <see cref="BreakerOpenFor"/> instead of letting everything through, so an
/// outage neither removes the limits nor adds a timeout to every request (ADR 0013).
/// </summary>
public sealed partial class RateLimitGate(ISlidingWindowLimiter limiter, TimeProvider clock, ILogger<RateLimitGate> logger)
{
    public static readonly TimeSpan BreakerOpenFor = TimeSpan.FromSeconds(5);

    private readonly InMemorySlidingWindowLimiter _fallback = new(clock);
    private long _openUntilTicks;

    /// <summary>True when the request may go on; otherwise the 429 has been written.</summary>
    public async Task<bool> AllowAsync(HttpContext http, RatePolicy policy)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(policy);
        var decision = await DecideAsync(policy, http.RequestAborted).ConfigureAwait(false);
        if (decision.Allowed)
        {
            return true;
        }

        var seconds = Math.Max(1, (int)Math.Ceiling(decision.RetryAfter.TotalSeconds));
        http.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        LogLimited(policy.Name);
        await GatewayProblems.WriteAsync(http, StatusCodes.Status429TooManyRequests, "rate_limited", "Too many requests",
            $"Retry in {seconds} s.").ConfigureAwait(false);
        return false;
    }

    private async Task<RateLimitDecision> DecideAsync(RatePolicy policy, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcTicks;
        if (now < Interlocked.Read(ref _openUntilTicks))
        {
            return await _fallback.HitAsync(policy.Key, policy.Limit, policy.Window, ct).ConfigureAwait(false);
        }

        try
        {
            return await limiter.HitAsync(policy.Key, policy.Limit, policy.Window, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Interlocked.Exchange(ref _openUntilTicks, now + BreakerOpenFor.Ticks);
            LogLimiterUnavailable(policy.Name, ex.GetType().Name);
            return await _fallback.HitAsync(policy.Key, policy.Limit, policy.Window, ct).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Shared rate limiter failed for {Policy} ({Error}); per-instance limits for the next seconds")]
    private partial void LogLimiterUnavailable(string policy, string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "Rate limited ({Policy})")]
    private partial void LogLimited(string policy);
}
