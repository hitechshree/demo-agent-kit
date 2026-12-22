using DemoAgent.Core.Api.Retention;
using DemoAgent.Shared.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Testing;

namespace DemoAgent.UnitTests.Security;

public sealed class RetentionJobTests
{
    internal static readonly DateTimeOffset Now = new(2026, 12, 16, 2, 0, 0, TimeSpan.Zero);

    internal sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    internal sealed class FakeStore(params TenantRetention[] tenants) : IRetentionStore
    {
        public Dictionary<Guid, List<(ExpiredSession Session, DateTimeOffset RequestedAt)>> Sessions { get; } = [];

        public List<(Guid Tenant, int Count, int Artefacts)> Deletes { get; } = [];

        public List<DateTimeOffset> Cutoffs { get; } = [];

        public List<(Guid Tenant, int Sessions, int Artefacts)> OrphanAudits { get; } = [];

        public List<DateTimeOffset> MeetingUrlCutoffs { get; } = [];

        public List<DateTimeOffset> PartitionCutoffs { get; } = [];

        public int OrphanVisitors { get; set; }

        public Guid? FailingTenant { get; init; }

        public List<DateTimeOffset> OAuthCutoffs { get; } = [];

        public int MeetingUrls { get; set; }

        public void Add(Guid tenant, DateTimeOffset requestedAt, params string[] refs)
        {
            if (!Sessions.TryGetValue(tenant, out var list))
            {
                Sessions[tenant] = list = [];
            }

            list.Add((new ExpiredSession(Guid.CreateVersion7(), refs), requestedAt));
        }

        public Task<IReadOnlyList<TenantRetention>> ListTenantsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TenantRetention>>(tenants);

        public Task<IReadOnlyList<ExpiredSession>> ListExpiredSessionsAsync(Guid tenantId, DateTimeOffset cutoff, int limit, CancellationToken ct)
        {
            if (tenantId == FailingTenant)
            {
                throw new InvalidOperationException("fk violation for someone@acme.test");
            }

            Cutoffs.Add(cutoff);
            var list = Sessions.GetValueOrDefault(tenantId) ?? [];
            return Task.FromResult<IReadOnlyList<ExpiredSession>>(
                [.. list.Where(s => s.RequestedAt < cutoff).OrderBy(s => s.RequestedAt).Take(limit).Select(s => s.Session)]);
        }

        public Task<int> DeleteSessionsAsync(Guid tenantId, IReadOnlyList<Guid> sessionIds, int artefacts, CancellationToken ct)
        {
            var removed = Sessions[tenantId].RemoveAll(s => sessionIds.Contains(s.Session.SessionId));
            Deletes.Add((tenantId, removed, artefacts));
            return Task.FromResult(removed);
        }

        public Task<int> DeleteOrphanVisitorsAsync(Guid tenantId, DateTimeOffset cutoff, int limit, CancellationToken ct)
        {
            var n = Math.Min(OrphanVisitors, limit);
            OrphanVisitors -= n;
            return Task.FromResult(n);
        }

        public Task<IReadOnlySet<Guid>> ExistingSessionsAsync(Guid tenantId, IReadOnlyCollection<Guid> sessionIds, CancellationToken ct) =>
            Task.FromResult<IReadOnlySet<Guid>>(
                (Sessions.GetValueOrDefault(tenantId) ?? []).Select(s => s.Session.SessionId).Where(sessionIds.Contains).ToHashSet());

        public Task AuditOrphanArtefactsAsync(Guid tenantId, int sessions, int artefacts, CancellationToken ct)
        {
            OrphanAudits.Add((tenantId, sessions, artefacts));
            return Task.CompletedTask;
        }

        public Task<int> PurgeMeetingUrlsAsync(DateTimeOffset leftBefore, CancellationToken ct)
        {
            MeetingUrlCutoffs.Add(leftBefore);
            return Task.FromResult(MeetingUrls);
        }

        public Task<int> DeleteExpiredOAuthStatesAsync(DateTimeOffset now, CancellationToken ct)
        {
            OAuthCutoffs.Add(now);
            return Task.FromResult(0);
        }

        public Task<IReadOnlyList<string>> DropSessionEventPartitionsAsync(DateTimeOffset olderThan, CancellationToken ct)
        {
            PartitionCutoffs.Add(olderThan);
            return Task.FromResult<IReadOnlyList<string>>(["session_events_2020_01"]);
        }
    }

    private static RetentionJob Job(IRetentionStore store, IObjectStore objects, FakeLogger<RetentionJob>? logger = null) =>
        new(store, objects, new FixedClock(), logger ?? new FakeLogger<RetentionJob>());

    private static string Ref(Guid tenant, ExpiredSession s, string file) => $"{ObjectKeys.SessionFolder(tenant, s.SessionId)}{file}";

    [Fact]
    public async Task Deletes_only_sessions_older_than_each_tenants_retention()
    {
        var shortT = Guid.CreateVersion7();
        var longT = Guid.CreateVersion7();
        var store = new FakeStore(new TenantRetention(shortT, 7), new TenantRetention(longT, 365));
        store.Add(shortT, Now.AddDays(-8));
        store.Add(shortT, Now.AddDays(-6));
        store.Add(longT, Now.AddDays(-8));

        var result = await Job(store, new InMemoryObjectStore()).RunAsync(default);

        Assert.Equal(new RetentionResult(2, 1, 0, 0, Partitions: 1), result);
        Assert.Single(store.Sessions[shortT]);
        Assert.Single(store.Sessions[longT]);
        Assert.Contains(Now.AddDays(-7), store.Cutoffs);
        Assert.Contains(Now.AddDays(-365), store.Cutoffs);
    }

    [Fact]
    public async Task A_failing_tenant_is_logged_without_details_and_the_others_are_still_purged()
    {
        var failing = Guid.CreateVersion7();
        var other = Guid.CreateVersion7();
        var store = new FakeStore(new TenantRetention(failing, 7), new TenantRetention(other, 7)) { FailingTenant = failing };
        store.Add(other, Now.AddDays(-8));
        var logger = new FakeLogger<RetentionJob>();

        await Job(store, new InMemoryObjectStore(), logger).RunAsync(default);

        Assert.Empty(store.Sessions[other]);
        Assert.Equal([Now], store.OAuthCutoffs);
        Assert.Single(store.PartitionCutoffs);
        var records = logger.Collector.GetSnapshot();
        Assert.Single(records, r => r.Message.Contains($"tenant {failing} failed", StringComparison.Ordinal));
        Assert.All(records, r => Assert.DoesNotContain("acme.test", r.Message, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Deletes_the_whole_session_folder_including_unreferenced_screenshots_before_the_rows()
    {
        var tenant = Guid.CreateVersion7();
        var store = new FakeStore(new TenantRetention(tenant, 30));
        store.Add(tenant, Now.AddDays(-40));
        var session = store.Sessions[tenant][0].Session;
        store.Sessions[tenant][0] = (session with
        {
            ArtefactRefs = [Ref(tenant, session, "recording.webm"), Ref(tenant, session, "transcript.json")],
        }, Now.AddDays(-40));
        var objects = new InMemoryObjectStore();
        foreach (var file in new[] { "recording.webm", "transcript.json", "screens/step-1.jpg" })
        {
            objects.Seed(Ref(tenant, session, file), Now.AddDays(-40));
        }

        objects.Seed($"{ObjectKeys.TenantSessions(tenant)}{Guid.CreateVersion7():D}/kept.json", Now);

        var result = await Job(store, objects).RunAsync(default);

        Assert.Equal(3, result.Artefacts);
        Assert.Single(objects.Keys);
        Assert.Equal((tenant, 1, 3), store.Deletes.Single());
    }

    [Fact]
    public async Task Foreign_refs_are_never_deleted_but_the_row_is()
    {
        var tenant = Guid.CreateVersion7();
        var store = new FakeStore(new TenantRetention(tenant, 30));
        var foreign = $"tenants/{Guid.CreateVersion7():D}/sessions/{Guid.CreateVersion7():D}/recording.mp4";
        store.Add(tenant, Now.AddDays(-40), foreign, "../../etc/passwd");
        var objects = new InMemoryObjectStore();
        objects.Seed(foreign, Now.AddDays(-40));
        var logger = new FakeLogger<RetentionJob>();

        var result = await Job(store, objects, logger).RunAsync(default);

        Assert.Equal([foreign], objects.Keys);
        Assert.Equal(1, result.Sessions);
        Assert.Contains(logger.Collector.GetSnapshot(), r => r.Message.Contains("outside its folder", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_failed_artefact_keeps_its_session_for_the_next_run()
    {
        var tenant = Guid.CreateVersion7();
        var store = new FakeStore(new TenantRetention(tenant, 30));
        store.Add(tenant, Now.AddDays(-50));
        store.Add(tenant, Now.AddDays(-40));
        var failing = store.Sessions[tenant][0].Session;
        var objects = new InMemoryObjectStore { FailOn = failing.SessionId.ToString("D") };

        var result = await Job(store, objects).RunAsync(default);

        Assert.Equal(new RetentionResult(1, 1, 0, 1, Partitions: 1), result);
        Assert.Equal(failing.SessionId, Assert.Single(store.Sessions[tenant]).Session.SessionId);
    }

    [Fact]
    public async Task Works_through_more_than_one_batch()
    {
        var tenant = Guid.CreateVersion7();
        var store = new FakeStore(new TenantRetention(tenant, 7));
        for (var i = 0; i < RetentionJob.BatchSize + 5; i++)
        {
            store.Add(tenant, Now.AddDays(-30).AddMinutes(i));
        }

        var result = await Job(store, new InMemoryObjectStore()).RunAsync(default);

        Assert.Equal(RetentionJob.BatchSize + 5, result.Sessions);
        Assert.Equal(2, store.Deletes.Count);
        Assert.Empty(store.Sessions[tenant]);
    }

    [Fact]
    public async Task Purges_orphan_visitors_meeting_urls_and_partitions_past_the_longest_retention()
    {
        var a = Guid.CreateVersion7();
        var b = Guid.CreateVersion7();
        var store = new FakeStore(new TenantRetention(a, 30), new TenantRetention(b, 400)) { OrphanVisitors = 3, MeetingUrls = 2 };

        var result = await Job(store, new InMemoryObjectStore()).RunAsync(default);

        Assert.Equal(3, result.Visitors);
        Assert.Equal(2, result.MeetingUrls);
        Assert.Equal(1, result.Partitions);
        Assert.Equal([Now - RetentionJob.MeetingUrlRetention], store.MeetingUrlCutoffs);
        Assert.Equal([Now.AddDays(-400)], store.PartitionCutoffs);
    }

    [Fact]
    public async Task Without_tenants_no_partition_is_dropped()
    {
        var store = new FakeStore();

        var result = await Job(store, new InMemoryObjectStore()).RunAsync(default);

        Assert.Equal(0, result.Partitions);
        Assert.Empty(store.PartitionCutoffs);
    }

    [Theory]
    [InlineData("tenants/{t}/sessions/{s}/transcript.json", true)]
    [InlineData("tenants/{t}/sessions/{s}/../other/x", false)]
    [InlineData("tenants/{t}/sessions/{s}\\x", false)]
    [InlineData("tenants/{t}/sessions/other/x", false)]
    [InlineData("", false)]
    public void Own_ref_check(string pattern, bool own)
    {
        var t = Guid.CreateVersion7();
        var s = Guid.CreateVersion7();
        var reference = pattern.Replace("{t}", t.ToString("D"), StringComparison.Ordinal).Replace("{s}", s.ToString("D"), StringComparison.Ordinal);
        Assert.Equal(own, RetentionJob.IsOwnRef(reference, t, s));
    }

    [Theory]
    [InlineData(null, null, false, 24)]
    [InlineData("true", "6", true, 6)]
    [InlineData("1", null, true, 24)]
    [InlineData("false", "168", false, 168)]
    public void Options_read_the_environment(string? enabled, string? hours, bool expectEnabled, int expectHours)
    {
        var values = new Dictionary<string, string?> { ["RETENTION_JOB_ENABLED"] = enabled, ["RETENTION_INTERVAL_HOURS"] = hours };
        var options = RetentionOptions.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        Assert.Equal(expectEnabled, options.Enabled);
        Assert.Equal(TimeSpan.FromHours(expectHours), options.Interval);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("169")]
    [InlineData("abc")]
    public void Options_reject_bad_intervals(string hours)
    {
        var values = new Dictionary<string, string?> { ["RETENTION_INTERVAL_HOURS"] = hours };
        Assert.Throws<InvalidOperationException>(() =>
            RetentionOptions.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(values).Build()));
    }

    private sealed class ThrowingStore : IRetentionStore
    {
        public int Calls { get; private set; }

        public Task<IReadOnlyList<TenantRetention>> ListTenantsAsync(CancellationToken ct)
        {
            Calls++;
            throw new InvalidOperationException("db down");
        }

        public Task<IReadOnlyList<ExpiredSession>> ListExpiredSessionsAsync(Guid tenantId, DateTimeOffset cutoff, int limit, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<int> DeleteSessionsAsync(Guid tenantId, IReadOnlyList<Guid> sessionIds, int artefacts, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<int> DeleteOrphanVisitorsAsync(Guid tenantId, DateTimeOffset cutoff, int limit, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<IReadOnlySet<Guid>> ExistingSessionsAsync(Guid tenantId, IReadOnlyCollection<Guid> sessionIds, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task AuditOrphanArtefactsAsync(Guid tenantId, int sessions, int artefacts, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<int> PurgeMeetingUrlsAsync(DateTimeOffset leftBefore, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> DeleteExpiredOAuthStatesAsync(DateTimeOffset now, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<string>> DropSessionEventPartitionsAsync(DateTimeOffset olderThan, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private static async Task RunServiceAsync(IRetentionStore store, Func<bool> done, FakeLogger<RetentionService> logger)
    {
        var services = new ServiceCollection()
            .AddSingleton(Job(store, new InMemoryObjectStore()))
            .BuildServiceProvider();
        using var service = new RetentionService(services, new RetentionOptions(true, TimeSpan.FromHours(1)), logger,
            TimeSpan.FromMilliseconds(20));
        await service.StartAsync(default);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!done() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        await service.StopAsync(default);
    }

    [Fact]
    public async Task Service_runs_the_job_at_start()
    {
        var tenant = Guid.CreateVersion7();
        var store = new FakeStore(new TenantRetention(tenant, 7));
        store.Add(tenant, Now.AddDays(-30));
        await RunServiceAsync(store, () => store.PartitionCutoffs.Count > 0, new FakeLogger<RetentionService>());
        Assert.Single(store.Deletes);
    }

    [Fact]
    public async Task Service_logs_failures_without_details_and_retries()
    {
        var store = new ThrowingStore();
        var logger = new FakeLogger<RetentionService>();
        await RunServiceAsync(store, () => store.Calls >= 2, logger);
        Assert.True(store.Calls >= 2);
        var record = logger.Collector.GetSnapshot()[0];
        Assert.Contains("InvalidOperationException", record.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("db down", record.Message, StringComparison.Ordinal);
    }
}
