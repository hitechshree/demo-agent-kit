extern alias orchestrator;

using System.Text.Json;
using DemoAgent.Shared.Egress;
using DemoAgent.Shared.Redis;
using orchestrator::DemoAgent.Orchestrator.Pool;
using StackExchange.Redis;
using Testcontainers.Redis;

namespace DemoAgent.IntegrationTests.Orchestrator;

/// <summary>
/// The egress allowlist writer against Redis (TEST_REDIS_CONNECTION, e.g. fakeredis, otherwise Testcontainers): the
/// exact layout infra/egress-proxy/egress_allowlist.py reads (ADR 0044).
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "Redis")]
public sealed class RedisEgressAllowlistStoreTests : IAsyncLifetime
{
    private readonly Guid _session = Guid.CreateVersion7();
    private readonly Guid _app = Guid.CreateVersion7();
    private RedisContainer? _container;
    private ConnectionMultiplexer? _redis;

    private ConnectionMultiplexer Redis => _redis ?? throw new InvalidOperationException("Not initialised.");

    private IDatabase Db => Redis.GetDatabase();

    private RedisEgressAllowlistStore Store => new(Redis);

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
            await Db.KeyDeleteAsync([EgressKeys.SessionKey(_session), EgressKeys.AppKey(_app)]);
            await _redis.DisposeAsync();
        }

        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_grant_holds_the_token_hash_app_and_allowlist_with_a_ttl()
    {
        var token = EgressKeys.NewProxyToken();
        await Store.GrantSessionAsync(_session, _app, ["https://app.acme.test/**", "https://bücher.example/**"], token, 30, default);

        var key = EgressKeys.SessionKey(_session);
        var fields = (await Db.HashGetAllAsync(key)).ToDictionary(e => e.Name.ToString(), e => e.Value.ToString());
        Assert.Equal(["app_id", "token_sha256", "url_allowlist"], fields.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(EgressKeys.TokenSha256(token), fields["token_sha256"]);
        Assert.DoesNotContain(token, string.Concat(fields.Values), StringComparison.Ordinal);
        Assert.Equal(_app.ToString("D"), fields["app_id"]);
        Assert.Equal(["https://app.acme.test/**", "https://bücher.example/**"], JsonSerializer.Deserialize<string[]>(fields["url_allowlist"])!);
        var ttl = await Db.KeyTimeToLiveAsync(key);
        Assert.InRange(ttl!.Value, TimeSpan.FromMinutes(39), TimeSpan.FromMinutes(40));
    }

    [Fact]
    public async Task A_regrant_replaces_every_field_and_revoke_deletes()
    {
        await Store.GrantSessionAsync(_session, _app, ["https://a.test/**"], EgressKeys.NewProxyToken(), 30, default);
        await Db.HashSetAsync(EgressKeys.SessionKey(_session), "stale", "x");
        await Store.GrantSessionAsync(_session, _app, ["https://b.test/**"], EgressKeys.NewProxyToken(), 5, default);
        Assert.False(await Db.HashExistsAsync(EgressKeys.SessionKey(_session), "stale"));

        await Store.RevokeSessionAsync(_session, default);
        Assert.False(await Db.KeyExistsAsync(EgressKeys.SessionKey(_session)));
        await Store.RevokeSessionAsync(_session, default); // idempotent
    }

    [Fact]
    public async Task An_app_publish_overwrites_the_current_allowlist_with_a_ttl()
    {
        await Store.PublishAppAsync(_app, ["https://a.test/**"], default);
        await Store.PublishAppAsync(_app, ["https://b.test/**"], default);
        var key = EgressKeys.AppKey(_app);
        Assert.Equal("[\"https://b.test/**\"]", (await Db.HashGetAsync(key, "url_allowlist")).ToString());
        var ttl = await Db.KeyTimeToLiveAsync(key);
        Assert.InRange(ttl!.Value, TimeSpan.FromHours(23.9), TimeSpan.FromHours(24));
    }

    [Fact]
    public async Task Ending_a_session_drops_its_grant_with_the_assignment()
    {
        var region = "t" + Guid.NewGuid().ToString("N")[..8];
        var pool = new RedisWorkerPool(Redis);
        await pool.RecordAssignmentAsync(region, new WorkerAssignmentRecord(_session, Guid.CreateVersion7(), "w-abc", DateTimeOffset.UtcNow), default);
        await Store.GrantSessionAsync(_session, _app, ["https://a.test/**"], EgressKeys.NewProxyToken(), 30, default);

        await pool.RemoveAssignmentAsync(region, _session, default);

        Assert.Null(await pool.AssignmentAsync(region, _session, default));
        Assert.False(await Db.KeyExistsAsync(EgressKeys.SessionKey(_session)));
    }
}
