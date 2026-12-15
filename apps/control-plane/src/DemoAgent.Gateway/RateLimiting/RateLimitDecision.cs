namespace DemoAgent.Gateway.RateLimiting;

/// <summary>Outcome of one hit on a sliding window: allowed or not, and how long until a slot frees up.</summary>
public sealed record RateLimitDecision(bool Allowed, int Count, TimeSpan RetryAfter);
