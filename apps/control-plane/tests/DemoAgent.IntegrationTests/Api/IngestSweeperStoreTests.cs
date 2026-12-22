extern alias ingestion;
using DemoAgent.Core.Api.Data.Entities;
using ingestion::DemoAgent.Ingestion.Data;
using ingestion::DemoAgent.Ingestion.Sweeping;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using DbRoles = DemoAgent.IntegrationTests.Database.Roles;

namespace DemoAgent.IntegrationTests.Api;

/// <summary>
/// B-006 / ADR 0047 on PostgreSQL: the ops-role finder sees stuck sources of every tenant, the app-role store resets or
/// fails them only under the row's tenant (RLS), and a run that claimed the source meanwhile is never reset.
/// </summary>
[Collection(ApiTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class IngestSweeperStoreTests(ApiFixture api)
{
    private const string Error = "Ingestion stopped without finishing.";

    private NpgsqlDataSource AppDataSource()
    {
        var builder = new NpgsqlDataSourceBuilder(api.Db.ConnectionFor(DbRoles.App));
        builder.UseVector();
        return builder.Build();
    }

    private async Task<Guid> SourceAsync(Guid tenant, string status, int minutesAgo, int retries = 0)
    {
        var id = Guid.CreateVersion7();
        await using (var db = api.Db.CreateDb(DbRoles.App, tenant))
        {
            db.KnowledgeSources.Add(new KnowledgeSource
            {
                Id = id, TenantId = tenant, Type = "url", Uri = $"https://docs.test/{id}", Status = status,
                IngestingSince = status == "ingesting" ? DateTimeOffset.UtcNow.AddMinutes(-minutesAgo) : null,
                IngestRetries = retries,
            });
            await db.SaveChangesAsync();
        }

        return id;
    }

    private Task<string?> StatusAsync(Guid id) =>
        api.Db.ScalarAsync<string>($"SELECT status || '/' || ingest_retries || '/' || (ingesting_since IS NULL) FROM knowledge.sources WHERE id = '{id}'");

    [Fact]
    public async Task Finder_lists_stuck_sources_of_every_tenant_oldest_first()
    {
        var oldA = await SourceAsync(api.TenantA, "ingesting", 600);
        var oldB = await SourceAsync(api.TenantB, "ingesting", 500);
        var fresh = await SourceAsync(api.TenantA, "ingesting", 1);
        var ready = await SourceAsync(api.TenantA, "ready", 0);

        await using var finder = new NpgsqlStuckSourceFinder(NpgsqlDataSource.Create(api.Db.ConnectionFor(DbRoles.Ops)));
        var stuck = await finder.FindAsync(DateTimeOffset.UtcNow.AddMinutes(-30), 1000, default);
        var ids = stuck.Select(s => s.SourceId).ToList();

        Assert.Contains(new StuckSource(api.TenantA, oldA), stuck);
        Assert.Contains(new StuckSource(api.TenantB, oldB), stuck);
        Assert.True(ids.IndexOf(oldA) < ids.IndexOf(oldB));
        Assert.DoesNotContain(fresh, ids);
        Assert.DoesNotContain(ready, ids);
        Assert.Single(await finder.FindAsync(DateTimeOffset.UtcNow.AddMinutes(-30), 1, default));
    }

    [Fact]
    public async Task Store_resets_counts_fails_restores_and_respects_rls()
    {
        var cutoff = DateTimeOffset.UtcNow.AddMinutes(-30);
        var stuck = await SourceAsync(api.TenantA, "ingesting", 60);
        var exhausted = await SourceAsync(api.TenantA, "ingesting", 60, retries: 3);
        var fresh = await SourceAsync(api.TenantA, "ingesting", 1);
        var otherTenant = await SourceAsync(api.TenantB, "ingesting", 60);
        await using var dataSource = AppDataSource();
        var store = new NpgsqlKnowledgeStore(dataSource);

        Assert.Equal(StuckOutcome.Requeued, await store.ResetStuckAsync(api.TenantA, stuck, cutoff, 3, Error, default));
        Assert.Equal("pending/1/True", await StatusAsync(stuck));
        Assert.Equal(StuckOutcome.Skipped, await store.ResetStuckAsync(api.TenantA, stuck, cutoff, 3, Error, default));

        Assert.Equal(StuckOutcome.Failed, await store.ResetStuckAsync(api.TenantA, exhausted, cutoff, 3, Error, default));
        Assert.Equal("error/3/True", await StatusAsync(exhausted));
        Assert.Equal(Error, await api.Db.ScalarAsync<string>($"SELECT last_error FROM knowledge.sources WHERE id = '{exhausted}'"));

        Assert.Equal(StuckOutcome.Skipped, await store.ResetStuckAsync(api.TenantA, fresh, cutoff, 3, Error, default));
        Assert.Equal("ingesting/0/False", await StatusAsync(fresh));

        // RLS: the wrong tenant cannot touch the row.
        Assert.Equal(StuckOutcome.Skipped, await store.ResetStuckAsync(api.TenantA, otherTenant, cutoff, 3, Error, default));
        Assert.Equal("ingesting/0/False", await StatusAsync(otherTenant));

        // A failed re-enqueue: back to ingesting at the cutoff, retry not counted; a claim restarts the clock.
        await store.RestoreStuckAsync(api.TenantA, stuck, cutoff, default);
        Assert.Equal("ingesting/0/False", await StatusAsync(stuck));
        Assert.NotNull(await store.ClaimAsync(api.TenantA, stuck, default));
        Assert.Equal(StuckOutcome.Skipped, await store.ResetStuckAsync(api.TenantA, stuck, cutoff, 3, Error, default));
        Assert.True(await api.Db.ScalarAsync<bool>($"SELECT ingesting_since > now() - interval '1 minute' FROM knowledge.sources WHERE id = '{stuck}'"));

        // Success clears the clock and the retry count.
        await api.Db.ScalarAsync<int>($"UPDATE knowledge.sources SET ingest_retries = 2 WHERE id = '{stuck}'");
        Assert.NotNull(await store.ReplaceAsync(api.TenantA, stuck, [], [], default));
        Assert.Equal("ready/0/True", await StatusAsync(stuck));
        await store.FailAsync(api.TenantA, fresh, "boom", default);
        Assert.Equal("error/0/True", await StatusAsync(fresh));
    }

    [Fact]
    public async Task Sweep_end_to_end_requeues_under_the_rows_tenant()
    {
        var stuckB = await SourceAsync(api.TenantB, "ingesting", 90);
        await using var dataSource = AppDataSource();
        await using var finder = new NpgsqlStuckSourceFinder(NpgsqlDataSource.Create(api.Db.ConnectionFor(DbRoles.Ops)));
        var queue = new RecordingQueue();
        var sweeper = new IngestSweeper(finder, new NpgsqlKnowledgeStore(dataSource), queue,
            new IngestSweepOptions { BatchSize = 1000 }, TimeProvider.System, NullLogger<IngestSweeper>.Instance);

        var result = await sweeper.RunAsync(default);

        Assert.True(result.Requeued >= 1);
        Assert.Contains((api.TenantB, stuckB), queue.Sent);
        Assert.Equal("pending/1/True", await StatusAsync(stuckB));
    }

    [Fact]
    public async Task Manual_ingest_resets_the_retry_count()
    {
        var id = await SourceAsync(api.TenantA, "error", 0, retries: 3);
        var response = await api.Client(DemoAgent.Core.Api.Auth.Roles.Editor)
            .PostAsync(new Uri($"/v1/knowledge-sources/{id}/ingest", UriKind.Relative), null);
        Assert.Equal(System.Net.HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("pending/0/True", await StatusAsync(id));
    }

    private sealed class RecordingQueue : IIngestRequeue
    {
        public List<(Guid Tenant, Guid Source)> Sent { get; } = [];

        public Task<bool> EnqueueAsync(Guid tenantId, Guid sourceId, CancellationToken ct)
        {
            Sent.Add((tenantId, sourceId));
            return Task.FromResult(true);
        }
    }
}
