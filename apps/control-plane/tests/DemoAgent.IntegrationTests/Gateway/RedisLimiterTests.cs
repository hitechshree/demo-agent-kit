extern alias gateway;

using DemoAgent.Shared.Redis;
using gateway::DemoAgent.Gateway.RateLimiting;
using StackExchange.Redis;
using Testcontainers.Redis;

namespace DemoAgent.IntegrationTests.Gateway;

/// <summary>
/// The Redis sliding window against a real Redis 7: TEST_REDIS_CONNECTION (redis://host:port/db) when set, otherwise a
/// Testcontainers redis:7-alpine (needs Docker). Category Redis so machines without either can exclude it.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "Redis")]
public sealed class RedisLimiterTests : IAsyncLifetime
{
    private RedisContainer? _container;
    private ConnectionMultiplexer? _redis;

    public async Task InitializeAsync()
    {
        var url = Environment.GetEnvironmentVariable("TEST_REDIS_CONNECTION");
        if (string.IsNullOrWhiteSpace(url))
        {
            _container = new RedisBuilder("redis:7-alpine").Build();
            await _container.StartAsync();
            url = "redis://" + _container.Hostname + ":" + _container.GetMappedPublicPort(6379) + "/0";
        }

        _redis = await ConnectionMultiplexer.ConnectAsync(RedisUrl.Parse(url));
    }

    public async Task DisposeAsync()
    {
        if (_redis is not null)
        {
            await _redis.DisposeAsync();
        }

        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    private RedisSlidingWindowLimiter Limiter => new(_redis ?? throw new InvalidOperationException("Not initialised."));

    [Fact]
    public async Task Allows_up_to_the_limit_then_reports_when_a_slot_frees()
    {
        var key = "test:" + Guid.NewGuid().ToString("N");
        Assert.True((await Limiter.HitAsync(key, 2, TimeSpan.FromSeconds(30), default)).Allowed);
        Assert.True((await Limiter.HitAsync(key, 2, TimeSpan.FromSeconds(30), default)).Allowed);
        var refused = await Limiter.HitAsync(key, 2, TimeSpan.FromSeconds(30), default);
        Assert.False(refused.Allowed);
        Assert.Equal(2, refused.Count);
        Assert.InRange(refused.RetryAfter, TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(30));
        var ttl = await _redis!.GetDatabase().KeyTimeToLiveAsync(RedisSlidingWindowLimiter.KeyPrefix + key);
        Assert.NotNull(ttl);
    }

    [Fact]
    public async Task Window_slides()
    {
        var key = "test:" + Guid.NewGuid().ToString("N");
        Assert.True((await Limiter.HitAsync(key, 1, TimeSpan.FromMilliseconds(300), default)).Allowed);
        Assert.False((await Limiter.HitAsync(key, 1, TimeSpan.FromMilliseconds(300), default)).Allowed);
        await Task.Delay(400);
        Assert.True((await Limiter.HitAsync(key, 1, TimeSpan.FromMilliseconds(300), default)).Allowed);
    }

    [Fact]
    public async Task Concurrent_hits_never_exceed_the_limit()
    {
        var key = "test:" + Guid.NewGuid().ToString("N");
        var results = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => Limiter.HitAsync(key, 10, TimeSpan.FromMinutes(1), default)));
        Assert.Equal(10, results.Count(r => r.Allowed));
    }
}
