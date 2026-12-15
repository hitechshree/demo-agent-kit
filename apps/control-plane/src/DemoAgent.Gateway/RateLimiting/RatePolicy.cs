namespace DemoAgent.Gateway.RateLimiting;

/// <summary>One rate-limited bucket: policy name (for logs), counter key, hits allowed per window.</summary>
public sealed record RatePolicy(string Name, string Key, int Limit, TimeSpan Window);
