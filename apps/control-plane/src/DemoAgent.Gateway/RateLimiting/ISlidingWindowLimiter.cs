namespace DemoAgent.Gateway.RateLimiting;

/// <summary>Sliding-window counter (03-api.md section 2): at most <c>limit</c> hits per key within <c>window</c>.</summary>
public interface ISlidingWindowLimiter
{
    /// <summary>Records a hit if the window has room; a refused hit is not recorded.</summary>
    Task<RateLimitDecision> HitAsync(string key, int limit, TimeSpan window, CancellationToken ct);
}
