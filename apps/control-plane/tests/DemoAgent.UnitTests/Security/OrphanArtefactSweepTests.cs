using DemoAgent.Core.Api.Retention;
using DemoAgent.Shared.Storage;
using Microsoft.Extensions.Logging.Testing;
using static DemoAgent.UnitTests.Security.RetentionJobTests;

namespace DemoAgent.UnitTests.Security;

public sealed class OrphanArtefactSweepTests
{
    private static OrphanArtefactSweep Sweep(IRetentionStore store, IObjectStore objects, FakeLogger? logger = null) =>
        new(store, objects, new FixedClock(), logger ?? new FakeLogger());

    [Fact]
    public async Task Deletes_old_folders_of_missing_sessions_only_and_audits_them()
    {
        var tenant = Guid.CreateVersion7();
        var store = new FakeStore(new TenantRetention(tenant, 30));
        store.Add(tenant, Now.AddDays(-1));
        var live = store.Sessions[tenant][0].Session.SessionId;
        var orphan = Guid.CreateVersion7();
        var fresh = Guid.CreateVersion7();
        var objects = new InMemoryObjectStore();
        objects.Seed($"{ObjectKeys.SessionFolder(tenant, live)}recording.webm", Now.AddDays(-3));
        objects.Seed($"{ObjectKeys.SessionFolder(tenant, orphan)}screens/a.jpg", Now.AddDays(-3));
        objects.Seed($"{ObjectKeys.SessionFolder(tenant, orphan)}screens/b.jpg", Now.AddDays(-2));
        objects.Seed($"{ObjectKeys.SessionFolder(tenant, fresh)}screens/a.jpg", Now.AddHours(-1));
        objects.Seed($"{ObjectKeys.TenantSessions(tenant)}not-a-session/x.json", Now.AddDays(-9));
        objects.Seed($"{ObjectKeys.TenantSessions(tenant)}loose.json", Now.AddDays(-9));

        var result = await Sweep(store, objects).RunAsync(tenant, default);

        Assert.Equal(1, result.OrphanSessions);
        Assert.Equal(2, result.OrphanArtefacts);
        Assert.DoesNotContain(objects.Keys, k => k.Contains(orphan.ToString("D"), StringComparison.Ordinal));
        Assert.Equal(4, objects.Keys.Count);
        Assert.Equal((tenant, 1, 2), store.OrphanAudits.Single());
    }

    [Fact]
    public async Task A_folder_with_a_recent_object_is_kept()
    {
        var tenant = Guid.CreateVersion7();
        var orphan = Guid.CreateVersion7();
        var objects = new InMemoryObjectStore();
        objects.Seed($"{ObjectKeys.SessionFolder(tenant, orphan)}old.jpg", Now.AddDays(-5));
        objects.Seed($"{ObjectKeys.SessionFolder(tenant, orphan)}new.jpg", Now.AddHours(-2));
        var store = new FakeStore(new TenantRetention(tenant, 30));

        var result = await Sweep(store, objects).RunAsync(tenant, default);

        Assert.Equal(0, result.OrphanSessions);
        Assert.Equal(2, objects.Keys.Count);
        Assert.Empty(store.OrphanAudits);
    }

    [Fact]
    public async Task Store_failures_are_logged_and_left_for_the_next_run()
    {
        var tenant = Guid.CreateVersion7();
        var orphan = Guid.CreateVersion7();
        var objects = new InMemoryObjectStore();
        objects.Seed($"{ObjectKeys.SessionFolder(tenant, orphan)}a.jpg", Now.AddDays(-5));
        var store = new FakeStore(new TenantRetention(tenant, 30));
        var logger = new FakeLogger();

        objects.FailOn = orphan.ToString("D");
        var deleteFailed = await Sweep(store, objects, logger).RunAsync(tenant, default);
        objects.FailOn = tenant.ToString("D");
        var listFailed = await Sweep(store, objects, logger).RunAsync(tenant, default);

        Assert.Equal(0, deleteFailed.OrphanSessions);
        Assert.Equal(0, listFailed.OrphanSessions);
        Assert.Single(objects.Keys);
        Assert.Equal(2, logger.Collector.Count);
        Assert.Empty(store.OrphanAudits);
    }

    [Fact]
    public async Task Stops_scanning_after_the_per_run_limit()
    {
        var tenant = Guid.CreateVersion7();
        var objects = new InMemoryObjectStore();
        for (var i = 0; i < OrphanArtefactSweep.MaxObjectsScanned + 1; i++)
        {
            objects.Seed($"{ObjectKeys.SessionFolder(tenant, Guid.CreateVersion7())}a.jpg", Now.AddDays(-5));
        }

        var result = await Sweep(new FakeStore(new TenantRetention(tenant, 30)), objects).RunAsync(tenant, default);

        Assert.Equal(OrphanArtefactSweep.MaxObjectsScanned, result.OrphanSessions);
        Assert.Single(objects.Keys);
    }
}
