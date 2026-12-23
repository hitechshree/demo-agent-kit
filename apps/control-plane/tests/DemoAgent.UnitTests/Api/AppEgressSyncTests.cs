using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Core.Api.Services;
using DemoAgent.Shared.Egress;
using Microsoft.Extensions.Logging.Abstractions;

namespace DemoAgent.UnitTests.Api;

/// <summary>Core.Api publishes an app's allowlist to the egress proxy keys after create/update (ADR 0044).</summary>
public sealed class AppEgressSyncTests
{
    private sealed class RecordingStore(Exception? failure = null, int failures = int.MaxValue) : IEgressAllowlistStore
    {
        public List<(Guid AppId, IReadOnlyList<string> Globs)> Published { get; } = [];

        public int Calls { get; private set; }

        public Task GrantSessionAsync(Guid sessionId, Guid appId, IReadOnlyList<string> urlAllowlist, string proxyToken, int maxMinutes,
            CancellationToken ct) => throw new NotSupportedException();

        public Task RevokeSessionAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();

        public Task PublishAppAsync(Guid appId, IReadOnlyList<string> urlAllowlist, CancellationToken ct)
        {
            Calls++;
            if (failure is not null && Calls <= failures)
            {
                throw failure;
            }

            Published.Add((appId, urlAllowlist));
            return Task.CompletedTask;
        }
    }

    private static TargetApp App() => new()
    {
        Id = Guid.CreateVersion7(), TenantId = Guid.CreateVersion7(), Name = "Acme", BaseUrl = "https://app.acme.test",
        UrlAllowlist = ["https://app.acme.test/**"], LoginMethod = "password", CredentialRef = "ref",
    };

    private static AppEgressSync Sync(IEgressAllowlistStore store) =>
        new(store, NullLogger<AppEgressSync>.Instance, TimeProvider.System, [TimeSpan.Zero, TimeSpan.Zero]);

    [Fact]
    public async Task Publishes_the_current_allowlist()
    {
        var store = new RecordingStore();
        var app = App();
        Assert.True(await Sync(store).PublishAsync(app, default));
        var published = Assert.Single(store.Published);
        Assert.Equal(app.Id, published.AppId);
        Assert.Equal(app.UrlAllowlist, published.Globs);
    }

    [Fact]
    public async Task A_redis_failure_does_not_fail_the_saved_change()
    {
        var store = new RecordingStore(new TimeoutException("redis"));
        Assert.False(await Sync(store).PublishAsync(App(), default));
        Assert.Empty(store.Published);
        Assert.Equal(3, store.Calls);
    }

    [Fact]
    public async Task A_transient_failure_is_retried_until_it_succeeds()
    {
        var store = new RecordingStore(new StackExchange.Redis.RedisException("down"), failures: 2);
        var app = App();
        Assert.True(await Sync(store).PublishAsync(app, default));
        Assert.Equal(3, store.Calls);
        Assert.Equal(app.Id, Assert.Single(store.Published).AppId);
    }

    [Fact]
    public async Task Other_failures_surface()
    {
        var store = new RecordingStore(new InvalidOperationException("bug"));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Sync(store).PublishAsync(App(), default));
        Assert.Equal(1, store.Calls);
    }
}
