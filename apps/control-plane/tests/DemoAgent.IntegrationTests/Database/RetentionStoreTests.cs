using System.Text.Json;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Core.Api.Retention;
using DemoAgent.Shared.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace DemoAgent.IntegrationTests.Database;

/// <summary>PostgresRetentionStore and RetentionJob against the real schema (ops role, FKs, partitions, audit log).</summary>
[Trait("Category", "Integration")]
[Collection(PostgresTestGroup.Name)]
public sealed class RetentionStoreTests(TwoTenantsFixture fx) : IClassFixture<TwoTenantsFixture>
{
    private sealed class NoObjects : IObjectStore
    {
        public List<string> Deleted { get; } = [];

        public Task PutAsync(string key, Stream content, string contentType, CancellationToken ct) => Task.CompletedTask;

        public Task<Stream?> GetAsync(string key, CancellationToken ct) => Task.FromResult<Stream?>(null);

        public Task DeleteAsync(string key, CancellationToken ct)
        {
            Deleted.Add(key);
            return Task.CompletedTask;
        }
    }

    private async Task<Guid> AddOldSessionAsync(int daysAgo)
    {
        var b = fx.TenantB;
        await using var db = fx.Db.CreateDb(Roles.App, b);
        var any = await db.Sessions.AsNoTracking().FirstAsync(s => s.Id == fx.SessionB);
        var id = Guid.CreateVersion7();
        db.Sessions.Add(new Session
        {
            Id = id, TenantId = b, AppId = any.AppId, PersonaId = any.PersonaId, MapVersionId = any.MapVersionId,
            Channel = "widget", Status = "completed", Region = "in", RequestedAt = DateTimeOffset.UtcNow.AddDays(-daysAgo),
            TranscriptRef = $"tenants/{b:D}/sessions/{id:D}/transcript.json",
        });
        await db.SaveChangesAsync();
        db.SessionEvents.Add(new SessionEvent
        {
            Id = Guid.CreateVersion7(), TenantId = b, SessionId = id, Ts = DateTimeOffset.UtcNow, Type = "session.started",
            Actor = "system", Payload = JsonDocument.Parse("{}"),
        });
        db.Briefs.Add(new Brief
        {
            Id = Guid.CreateVersion7(), TenantId = b, SessionId = id, Body = JsonDocument.Parse("{}"), LeadScore = "cold",
            Model = "fake", PromptVersion = "v1",
        });
        await db.SaveChangesAsync();
        return id;
    }

    [Fact]
    public async Task Job_purges_expired_sessions_with_briefs_events_and_artefacts_and_audits_it()
    {
        var old = await AddOldSessionAsync(daysAgo: 120);   // default retention is 90 days
        var recent = await AddOldSessionAsync(daysAgo: 10);
        var objects = new NoObjects();
        var job = new RetentionJob(new PostgresRetentionStore(fx.Db.Ops), objects, TimeProvider.System,
            NullLogger<RetentionJob>.Instance);

        var result = await job.RunAsync(default);

        Assert.True(result.Sessions >= 1);
        Assert.Contains($"tenants/{fx.TenantB:D}/sessions/{old:D}/transcript.json", objects.Deleted);
        await using var db = fx.Db.CreateDb(Roles.App, fx.TenantB);
        Assert.False(await db.Sessions.AnyAsync(s => s.Id == old));
        Assert.False(await db.Briefs.AnyAsync(b => b.SessionId == old));
        Assert.False(await db.SessionEvents.AnyAsync(e => e.SessionId == old));
        Assert.True(await db.Sessions.AnyAsync(s => s.Id == recent));
        Assert.True(await db.Sessions.AnyAsync(s => s.Id == fx.SessionB));
        Assert.True(await db.AuditLog.AnyAsync(a => a.Action == "retention.purged"));
    }

    [Fact]
    public async Task Store_lists_only_the_given_tenants_sessions()
    {
        var old = await AddOldSessionAsync(daysAgo: 200);
        var store = new PostgresRetentionStore(fx.Db.Ops);
        var cutoff = DateTimeOffset.UtcNow.AddDays(-100);

        var other = await store.ListExpiredSessionsAsync(Core.Api.Seed.DevSeeder.InternalTenantId, cutoff, 100, default);
        var mine = await store.ListExpiredSessionsAsync(fx.TenantB, cutoff, 100, default);

        Assert.DoesNotContain(other, s => s.SessionId == old);
        Assert.Contains(mine, s => s.SessionId == old);
        Assert.Equal(0, await store.DeleteSessionsAsync(fx.TenantB, [], 0, default));
        // Another tenant id never deletes tenant B's rows.
        Assert.Equal(0, await store.DeleteSessionsAsync(Core.Api.Seed.DevSeeder.InternalTenantId, [old], 0, default));
        Assert.Contains(await store.ListTenantsAsync(default), t => t.TenantId == fx.TenantB && t.RetentionDays == 90);
    }
}
