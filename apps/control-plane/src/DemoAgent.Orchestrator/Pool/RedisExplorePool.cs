using StackExchange.Redis;

namespace DemoAgent.Orchestrator.Pool;

/// <summary>
/// Explore workers register like session workers (heartbeat key <c>worker:&lt;id&gt;</c>, TTL 15 s, set before SADD) but
/// in their own set <c>workers:explore:&lt;region&gt;</c>, so a demo session never lands on an explorer and the other way
/// round (ADR 0043). SPOP hands each worker to exactly one job.
/// </summary>
public sealed class RedisExplorePool(IConnectionMultiplexer redis) : IExplorePool
{
    public static string ReadyKey(string region) => "workers:explore:" + region;

    public Task<string?> TakeReadyAsync(string region, CancellationToken ct) =>
        RedisWorkerPool.PopLiveAsync(redis.GetDatabase(), ReadyKey(region), ct);
}
