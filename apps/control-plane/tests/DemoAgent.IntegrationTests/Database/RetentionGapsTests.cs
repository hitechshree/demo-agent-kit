using DemoAgent.Core.Api.Retention;
using DemoAgent.Shared.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace DemoAgent.IntegrationTests.Database;

/// <summary>
/// Retention gaps closed by ADR 0042 against the real schema: meeting rows of purged sessions, orphan visitors, meeting
/// URLs, orphan artefact folders and expired session_events partitions, all through the ops role.
/// </summary>
[Trait("Category", "Integration")]
[Collection(PostgresTestGroup.Name)]
public sealed class RetentionGapsTests(TwoTenantsFixture fx) : IClassFixture<TwoTenantsFixture>
{
    private PostgresRetentionStore Store => new(fx.Db.Ops);

    private async Task<int> OpsAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = fx.Db.Ops.CreateCommand(sql);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return await command.ExecuteNonQueryAsync();
    }

    private async Task<Guid> AddSessionAsync(DateTimeOffset requestedAt, Guid? visitor = null)
    {
        var id = Guid.CreateVersion7();
        await OpsAsync("""
            INSERT INTO core.sessions (id, tenant_id, app_id, persona_id, map_version_id, visitor_id, channel, status, region, requested_at)
            SELECT @id, tenant_id, app_id, persona_id, map_version_id, @visitor, 'meeting', 'completed', 'in', @at
            FROM core.sessions WHERE id = @template
            """, ("id", id), ("visitor", (object?)visitor ?? DBNull.Value), ("at", requestedAt), ("template", fx.SessionB));
        return id;
    }

    private async Task<Guid> AddVisitorAsync(DateTimeOffset lastSeen)
    {
        var id = Guid.CreateVersion7();
        await OpsAsync("INSERT INTO core.visitors (id, tenant_id, email, last_seen_at) VALUES (@id, @t, @e, @at)",
            ("id", id), ("t", fx.TenantB), ("e", $"{id:N}@acme.test"), ("at", lastSeen));
        return id;
    }

    private async Task<Guid> AddBotAsync(Guid session, DateTimeOffset? leftAt)
    {
        var id = Guid.CreateVersion7();
        await OpsAsync("""
            INSERT INTO meetings.meeting_bots (id, tenant_id, session_id, platform, meeting_url_enc, provider, bot_name, status, left_at)
            VALUES (@id, @t, @s, 'zoom', '\x01'::bytea, 'fake', 'Ava', @status, @left)
            """, ("id", id), ("t", fx.TenantB), ("s", session), ("status", leftAt is null ? "in_call" : "left"),
            ("left", (object?)leftAt ?? DBNull.Value));
        return id;
    }

    [Fact]
    public async Task Purging_a_meeting_session_also_deletes_its_bot_participants_and_webhook_deliveries()
    {
        var session = await AddSessionAsync(DateTimeOffset.UtcNow.AddDays(-200));
        await AddBotAsync(session, DateTimeOffset.UtcNow.AddDays(-200));
        await OpsAsync("""
            INSERT INTO meetings.participants (id, tenant_id, session_id, display_name, first_seen_at)
            VALUES (@id, @t, @s, 'Priya', now())
            """, ("id", Guid.CreateVersion7()), ("t", fx.TenantB), ("s", session));
        var integration = Guid.CreateVersion7();
        await OpsAsync("""
            INSERT INTO core.integrations (id, tenant_id, type, config) VALUES (@id, @t, 'webhook', '{}'::jsonb);
            INSERT INTO core.integration_deliveries (id, tenant_id, integration_id, kind, event_type, event_id, session_id, payload)
            VALUES (@d, @t, @id, 'webhook', 'brief.ready', @e, @s, '{"brief":"x"}'::jsonb)
            """, ("id", integration), ("t", fx.TenantB), ("d", Guid.CreateVersion7()), ("e", Guid.CreateVersion7()), ("s", session));

        Assert.Equal(1, await Store.DeleteSessionsAsync(fx.TenantB, [session], 0, default));

        Assert.Equal(0L, await fx.Db.ScalarAsync<long>($"SELECT count(*) FROM meetings.meeting_bots WHERE session_id = '{session}'"));
        Assert.Equal(0L, await fx.Db.ScalarAsync<long>($"SELECT count(*) FROM meetings.participants WHERE session_id = '{session}'"));
        Assert.Equal(0L, await fx.Db.ScalarAsync<long>($"SELECT count(*) FROM core.integration_deliveries WHERE session_id = '{session}'"));
    }

    [Fact]
    public async Task Only_expired_oauth_states_are_deleted()
    {
        var expired = Guid.CreateVersion7();
        var live = Guid.CreateVersion7();
        const string Insert = """
            INSERT INTO core.oauth_states (id, tenant_id, type, state_hash, code_verifier, expires_at)
            VALUES (@id, @t, 'hubspot', @hash, repeat('v', 43), @at)
            """;
        await OpsAsync(Insert, ("id", expired), ("t", fx.TenantB), ("hash", expired.ToString("N") + expired.ToString("N")),
            ("at", DateTimeOffset.UtcNow.AddMinutes(-1)));
        await OpsAsync(Insert, ("id", live), ("t", fx.TenantB), ("hash", live.ToString("N") + live.ToString("N")),
            ("at", DateTimeOffset.UtcNow.AddMinutes(10)));

        Assert.True(await Store.DeleteExpiredOAuthStatesAsync(DateTimeOffset.UtcNow, default) >= 1);

        Assert.Equal(0L, await fx.Db.ScalarAsync<long>($"SELECT count(*) FROM core.oauth_states WHERE id = '{expired}'"));
        Assert.Equal(1L, await fx.Db.ScalarAsync<long>($"SELECT count(*) FROM core.oauth_states WHERE id = '{live}'"));
    }

    [Fact]
    public async Task Only_old_visitors_without_sessions_are_deleted_and_audited()
    {
        var orphan = await AddVisitorAsync(DateTimeOffset.UtcNow.AddDays(-200));
        var recent = await AddVisitorAsync(DateTimeOffset.UtcNow.AddDays(-1));
        var withSession = await AddVisitorAsync(DateTimeOffset.UtcNow.AddDays(-200));
        await AddSessionAsync(DateTimeOffset.UtcNow, withSession);

        var deleted = await Store.DeleteOrphanVisitorsAsync(fx.TenantB, DateTimeOffset.UtcNow.AddDays(-90), 1000, default);
        var again = await Store.DeleteOrphanVisitorsAsync(fx.TenantB, DateTimeOffset.UtcNow.AddDays(-90), 1000, default);
        var otherTenant = await Store.DeleteOrphanVisitorsAsync(Core.Api.Seed.DevSeeder.InternalTenantId, DateTimeOffset.UtcNow, 1000, default);

        Assert.True(deleted >= 1);
        Assert.Equal(0, again);
        await using var db = fx.Db.CreateDb(Roles.App, fx.TenantB);
        Assert.False(await db.Visitors.AnyAsync(v => v.Id == orphan));
        Assert.True(await db.Visitors.AnyAsync(v => v.Id == recent));
        Assert.True(await db.Visitors.AnyAsync(v => v.Id == withSession));
        Assert.True(await db.AuditLog.AnyAsync(a => a.Action == "retention.visitors_purged"));
        Assert.True(otherTenant >= 0);
    }

    [Fact]
    public async Task Meeting_urls_are_nulled_24_hours_after_leaving_and_audited_per_tenant()
    {
        var session = await AddSessionAsync(DateTimeOffset.UtcNow);
        var old = await AddBotAsync(session, DateTimeOffset.UtcNow.AddHours(-30));
        var fresh = await AddBotAsync(session, DateTimeOffset.UtcNow.AddHours(-2));
        var live = await AddBotAsync(session, null);

        var purged = await Store.PurgeMeetingUrlsAsync(DateTimeOffset.UtcNow - RetentionJob.MeetingUrlRetention, default);

        Assert.True(purged >= 1);
        Assert.True(await fx.Db.ScalarAsync<bool>($"SELECT meeting_url_enc IS NULL FROM meetings.meeting_bots WHERE id = '{old}'"));
        Assert.False(await fx.Db.ScalarAsync<bool>($"SELECT meeting_url_enc IS NULL FROM meetings.meeting_bots WHERE id = '{fresh}'"));
        Assert.False(await fx.Db.ScalarAsync<bool>($"SELECT meeting_url_enc IS NULL FROM meetings.meeting_bots WHERE id = '{live}'"));
        await using var db = fx.Db.CreateDb(Roles.App, fx.TenantB);
        Assert.True(await db.AuditLog.AnyAsync(a => a.Action == "retention.meeting_urls_purged"));
        Assert.Equal(0, await Store.PurgeMeetingUrlsAsync(DateTimeOffset.UtcNow - RetentionJob.MeetingUrlRetention, default));
    }

    [Fact]
    public async Task Expired_partitions_are_dropped_and_recent_ones_kept()
    {
        await fx.Db.ScalarAsync<object>("""
            SET ROLE demoagent_migrator;
            CREATE TABLE core.session_events_2020_01 PARTITION OF core.session_events
              FOR VALUES FROM ('2020-01-01 00:00:00+00') TO ('2020-02-01 00:00:00+00');
            """);
        var current = $"session_events_{DateTimeOffset.UtcNow:yyyy_MM}";

        var dropped = await Store.DropSessionEventPartitionsAsync(DateTimeOffset.UtcNow.AddDays(-400), default);

        Assert.Contains("session_events_2020_01", dropped);
        Assert.DoesNotContain(current, dropped);
        Assert.Null(await fx.Db.ScalarAsync<string>("SELECT to_regclass('core.session_events_2020_01')::text"));
        Assert.NotNull(await fx.Db.ScalarAsync<string>($"SELECT to_regclass('core.{current}')::text"));
        await Assert.ThrowsAsync<PostgresException>(() => Store.DropSessionEventPartitionsAsync(DateTimeOffset.UtcNow, default));
    }

    [Fact]
    public async Task Job_deletes_orphan_artefact_folders_but_not_those_of_live_sessions()
    {
        var live = await AddSessionAsync(DateTimeOffset.UtcNow);
        var gone = Guid.CreateVersion7();
        var objects = new InMemoryObjectStore();
        objects.Seed(ObjectKeys.SessionFolder(fx.TenantB, live) + "recording.webm", DateTimeOffset.UtcNow.AddDays(-3));
        objects.Seed(ObjectKeys.SessionFolder(fx.TenantB, gone) + "screens/1.jpg", DateTimeOffset.UtcNow.AddDays(-3));
        var job = new RetentionJob(Store, objects, TimeProvider.System, NullLogger<RetentionJob>.Instance);

        var result = await job.RunAsync(default);

        Assert.Equal(1, result.OrphanSessions);
        Assert.Equal([ObjectKeys.SessionFolder(fx.TenantB, live) + "recording.webm"], objects.Keys);
        await using var db = fx.Db.CreateDb(Roles.App, fx.TenantB);
        Assert.True(await db.AuditLog.AnyAsync(a => a.Action == "retention.orphan_artefacts_purged"));
        Assert.Empty(await Store.ExistingSessionsAsync(fx.TenantB, [], default));
    }
}
