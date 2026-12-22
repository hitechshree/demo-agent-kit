using DemoAgent.Core.Api.Auth;

namespace DemoAgent.UnitTests.Api;

/// <summary>ADR 0041 amendment: the tenant access cache is bounded and eviction never weakens a suspension.</summary>
public sealed class TenantAccessCacheTests
{
    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 22, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>A fake database: tenant status per tenant id, counting reads.</summary>
    private sealed class FakeDb
    {
        public Dictionary<Guid, string> Status { get; } = [];

        public int Reads { get; private set; }

        public Task<TenantAccessInfo> LoadAsync(Guid tenant, string subject, CancellationToken ct)
        {
            Reads++;
            return Task.FromResult(new TenantAccessInfo(Status.GetValueOrDefault(tenant, "active"), "owner", "active"));
        }
    }

    [Fact]
    public async Task CacheNeverGrowsPastItsBound()
    {
        var clock = new ManualClock();
        var db = new FakeDb();
        var access = new TenantAccess(clock, 10, db.LoadAsync);

        for (var i = 0; i < 100; i++)
        {
            await access.GetAsync(Guid.NewGuid(), "s", CancellationToken.None);
            Assert.True(access.Count <= 10);
        }

        Assert.Equal(100, db.Reads);
    }

    [Fact]
    public async Task FullCacheEvictsOldestEntriesFirst()
    {
        var clock = new ManualClock();
        var db = new FakeDb();
        var access = new TenantAccess(clock, 3, db.LoadAsync);
        var oldest = Guid.NewGuid();

        await access.GetAsync(oldest, "s", CancellationToken.None);
        clock.Now += TimeSpan.FromSeconds(1);
        var middle = Guid.NewGuid();
        await access.GetAsync(middle, "s", CancellationToken.None);
        await access.GetAsync(Guid.NewGuid(), "s", CancellationToken.None);
        await access.GetAsync(Guid.NewGuid(), "s", CancellationToken.None);
        var reads = db.Reads;

        await access.GetAsync(middle, "s", CancellationToken.None);
        Assert.Equal(reads, db.Reads);
        await access.GetAsync(oldest, "s", CancellationToken.None);
        Assert.Equal(reads + 1, db.Reads);
    }

    [Fact]
    public async Task ExpiredEntriesAreDroppedBeforeLiveOnes()
    {
        var clock = new ManualClock();
        var db = new FakeDb();
        var access = new TenantAccess(clock, 4, db.LoadAsync);
        for (var i = 0; i < 3; i++)
        {
            await access.GetAsync(Guid.NewGuid(), "s", CancellationToken.None);
        }

        clock.Now += TenantAccess.Ttl;
        var live = Guid.NewGuid();
        await access.GetAsync(live, "s", CancellationToken.None);
        await access.GetAsync(Guid.NewGuid(), "s", CancellationToken.None);

        Assert.Equal(2, access.Count);
        var reads = db.Reads;
        await access.GetAsync(live, "s", CancellationToken.None);
        Assert.Equal(reads, db.Reads);
    }

    [Fact]
    public async Task SuspensionIsEnforcedAfterEviction()
    {
        var clock = new ManualClock();
        var db = new FakeDb();
        var access = new TenantAccess(clock, 5, db.LoadAsync);
        var tenant = Guid.NewGuid();
        Assert.Equal("active", (await access.GetAsync(tenant, "s", CancellationToken.None)).TenantStatus);

        // Suspended on another replica (no Invalidate here), then pushed out of this cache by other tenants.
        db.Status[tenant] = "suspended";
        for (var i = 0; i < 20; i++)
        {
            // Later reads expire later, so the first tenant is the one closest to expiry (equal expiries have no order).
            clock.Now += TimeSpan.FromMilliseconds(1);
            await access.GetAsync(Guid.NewGuid(), "s", CancellationToken.None);
        }

        Assert.Equal("suspended", (await access.GetAsync(tenant, "s", CancellationToken.None)).TenantStatus);
    }

    [Fact]
    public async Task SuspensionIsSeenWithinTtlAndAtOnceAfterInvalidate()
    {
        var clock = new ManualClock();
        var db = new FakeDb();
        var access = new TenantAccess(clock, TenantAccess.MaxEntries, db.LoadAsync);
        var tenant = Guid.NewGuid();
        await access.GetAsync(tenant, "s", CancellationToken.None);

        db.Status[tenant] = "suspended";
        Assert.Equal("active", (await access.GetAsync(tenant, "s", CancellationToken.None)).TenantStatus);
        clock.Now += TenantAccess.Ttl;
        Assert.Equal("suspended", (await access.GetAsync(tenant, "s", CancellationToken.None)).TenantStatus);

        db.Status[tenant] = "active";
        access.Invalidate(tenant);
        Assert.Equal(0, access.Count);
        Assert.Equal("active", (await access.GetAsync(tenant, "s", CancellationToken.None)).TenantStatus);
    }

    [Fact]
    public void RejectsANonPositiveBound()
    {
        var db = new FakeDb();
        Assert.Throws<ArgumentOutOfRangeException>(() => new TenantAccess(TimeProvider.System, 0, db.LoadAsync));
    }
}
