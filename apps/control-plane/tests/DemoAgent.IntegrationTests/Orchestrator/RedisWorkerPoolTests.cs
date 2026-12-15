extern alias orchestrator;

using DemoAgent.Shared.Redis;
using orchestrator::DemoAgent.Orchestrator.Pool;
using StackExchange.Redis;
using Testcontainers.Redis;

namespace DemoAgent.IntegrationTests.Orchestrator;

/// <summary>The worker pool against Redis: TEST_REDIS_CONNECTION when set, otherwise Testcontainers (needs Docker).</summary>
[Trait("Category", "Integration")]
[Trait("Category", "Redis")]
public sealed class RedisWorkerPoolTests : IAsyncLifetime
{
    private readonly string _region = "t" + Guid.NewGuid().ToString("N")[..8];
    private RedisContainer? _container;
    private ConnectionMultiplexer? _redis;

    private ConnectionMultiplexer Redis => _redis ?? throw new InvalidOperationException("Not initialised.");

    private RedisWorkerPool Pool => new(Redis);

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

    /// <summary>What a worker does when it becomes ready (04-worker.md section 1).</summary>
    private async Task<string> ReadyWorkerAsync(bool heartbeat = true)
    {
        var id = "w-" + Guid.NewGuid().ToString("N")[..8];
        var db = Redis.GetDatabase();
        await db.SetAddAsync(RedisWorkerPool.ReadyKey(_region), id);
        if (heartbeat)
        {
            await db.StringSetAsync(RedisWorkerPool.HeartbeatKey(id), "ready", TimeSpan.FromSeconds(15));
        }

        return id;
    }

    [Fact]
    public async Task Takes_each_ready_worker_once_and_skips_expired_ones()
    {
        await ReadyWorkerAsync(heartbeat: false);
        var alive = await ReadyWorkerAsync();
        await Redis.GetDatabase().SetAddAsync(RedisWorkerPool.ReadyKey(_region), "Bad.ID");
        await Redis.GetDatabase().StringSetAsync(RedisWorkerPool.HeartbeatKey("Bad.ID"), "ready");
        Assert.Equal(alive, await Pool.TakeReadyAsync(_region, default));
        Assert.Null(await Pool.TakeReadyAsync(_region, default));
        Assert.Equal(0, await Pool.ReadyCountAsync(_region, default));
    }

    [Fact]
    public async Task Concurrent_takes_never_share_a_worker()
    {
        var workers = new List<string>();
        for (var i = 0; i < 10; i++)
        {
            workers.Add(await ReadyWorkerAsync());
        }

        var taken = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Pool.TakeReadyAsync(_region, default)));
        Assert.Equal(workers.Order(StringComparer.Ordinal), taken.OfType<string>().Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Removes_stale_ready_members_and_tracks_assignments()
    {
        await ReadyWorkerAsync(heartbeat: false);
        var alive = await ReadyWorkerAsync();
        Assert.Equal(1, await Pool.RemoveStaleReadyAsync(_region, default));
        Assert.Equal(1, await Pool.ReadyCountAsync(_region, default));
        Assert.True(await Pool.IsAliveAsync(alive, default));
        Assert.False(await Pool.IsAliveAsync("nobody", default));

        var record = new WorkerAssignmentRecord(Guid.CreateVersion7(), Guid.CreateVersion7(), alive, DateTimeOffset.UtcNow);
        await Pool.RecordAssignmentAsync(_region, record, default);
        Assert.Equal([record], await Pool.AssignmentsAsync(_region, default));
        Assert.Equal(record, await Pool.AssignmentAsync(_region, record.SessionId, default));
        await Redis.GetDatabase().HashSetAsync(RedisWorkerPool.AssignmentsKey(_region), Guid.NewGuid().ToString(), "{not json");
        Assert.Equal([record], await Pool.AssignmentsAsync(_region, default));
        Assert.Equal(1, await Redis.GetDatabase().HashLengthAsync(RedisWorkerPool.AssignmentsKey(_region)));
        await Pool.RemoveAssignmentAsync(_region, record.SessionId, default);
        Assert.Empty(await Pool.AssignmentsAsync(_region, default));
        Assert.Null(await Pool.AssignmentAsync(_region, record.SessionId, default));
    }
}
