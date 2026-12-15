using StackExchange.Redis;

namespace DemoAgent.Gateway.RateLimiting;

/// <summary>
/// Sliding window in a Redis sorted set, one atomic script per hit: drop entries older than the window, count, add
/// the hit if there is room, and report when the oldest entry leaves the window. Time comes from Redis (TIME) so all
/// Gateway instances agree. Keys expire with their window.
/// </summary>
public sealed class RedisSlidingWindowLimiter(IConnectionMultiplexer redis) : ISlidingWindowLimiter
{
    public const string KeyPrefix = "rl:";

    private const string Script = """
        local t = redis.call('TIME')
        local now = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        local window = tonumber(ARGV[1])
        local limit = tonumber(ARGV[2])
        redis.call('ZREMRANGEBYSCORE', KEYS[1], '-inf', now - window)
        local count = redis.call('ZCARD', KEYS[1])
        if count < limit then
          redis.call('ZADD', KEYS[1], now, now .. ':' .. ARGV[3])
          redis.call('PEXPIRE', KEYS[1], window)
          return {1, count + 1, 0}
        end
        local oldest = redis.call('ZRANGE', KEYS[1], 0, 0, 'WITHSCORES')
        local retry = window
        if oldest[2] then retry = tonumber(oldest[2]) + window - now end
        return {0, count, retry}
        """;

    public async Task<RateLimitDecision> HitAsync(string key, int limit, TimeSpan window, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        var result = await redis.GetDatabase().ScriptEvaluateAsync(Script, [new RedisKey(KeyPrefix + key)],
            [(long)window.TotalMilliseconds, limit, Guid.NewGuid().ToString("N")]).WaitAsync(ct).ConfigureAwait(false);
        var values = (RedisResult[])result!;
        return new RateLimitDecision((long)values[0] == 1, (int)(long)values[1], TimeSpan.FromMilliseconds(Math.Max(0, (long)values[2])));
    }
}
