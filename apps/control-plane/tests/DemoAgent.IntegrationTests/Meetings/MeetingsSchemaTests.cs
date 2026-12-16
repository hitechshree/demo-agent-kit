using DemoAgent.IntegrationTests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace DemoAgent.IntegrationTests.Meetings;

/// <summary>The meetings schema: forced RLS on every table, tenant isolation, and the 0003 migration down and up.</summary>
[Trait("Category", "Integration")]
[Collection(PostgresTestGroup.Name)]
public sealed class MeetingsSchemaTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    private const string Allow = "{https://a.test/**}";
    private const string EmptyJson = "{}";
    private static readonly string[] Tables = ["meetings.meeting_bots", "meetings.participants", "meetings.calendar_connections"];

    [Fact]
    public async Task Every_meetings_table_has_forced_rls_and_a_tenant_policy()
    {
        foreach (var table in Tables)
        {
            Assert.True(await db.ScalarAsync<bool>($"""
                SELECT k.relrowsecurity AND k.relforcerowsecurity
                   AND EXISTS (SELECT FROM pg_policies p WHERE p.schemaname || '.' || p.tablename = '{table}'
                               AND p.qual LIKE '%app.tenant_id%' AND p.with_check LIKE '%app.tenant_id%')
                FROM pg_class k WHERE k.oid = '{table}'::regclass
                """), table);
            Assert.True(await db.ScalarAsync<bool>($"SELECT has_table_privilege('{Roles.App}', '{table}', 'INSERT')"), table);
        }
    }

    [Fact]
    public async Task Tenants_cannot_see_or_write_each_others_bots()
    {
        var a = Guid.CreateVersion7();
        var b = Guid.CreateVersion7();
        var app = Guid.CreateVersion7();
        var persona = Guid.CreateVersion7();
        var map = Guid.CreateVersion7();
        var session = Guid.CreateVersion7();
        var user = Guid.CreateVersion7();
        await ExecAsync(Roles.Ops, null, $"""
            INSERT INTO core.tenants (id, name, slug) VALUES ('{a}', 'Tenant A', 'a-{a.ToString("N")[..8]}'), ('{b}', 'Tenant B', 'b-{b.ToString("N")[..8]}');
            """);
        await ExecAsync(Roles.App, a, $"""
            INSERT INTO core.users (id, tenant_id, email, display_name, role) VALUES ('{user}', '{a}', 'u@a.test', 'U', 'owner');
            INSERT INTO core.target_apps (id, tenant_id, name, base_url, url_allowlist, login_method, credential_ref)
              VALUES ('{app}', '{a}', 'App', 'https://a.test', '{Allow}', 'none', 'x');
            INSERT INTO core.personas (id, tenant_id, name, display_title, voice, qualification_fields)
              VALUES ('{persona}', '{a}', 'Ava', 'Guide', '{EmptyJson}', '[]');
            INSERT INTO core.product_maps (id, tenant_id, app_id, version, status, source)
              VALUES ('{map}', '{a}', '{app}', 1, 'draft', 'manual');
            INSERT INTO core.sessions (id, tenant_id, app_id, persona_id, map_version_id, channel, status, region)
              VALUES ('{session}', '{a}', '{app}', '{persona}', '{map}', 'meeting', 'requested', 'in');
            INSERT INTO meetings.meeting_bots (id, tenant_id, session_id, platform, meeting_url_enc, bot_name, status)
              VALUES ('{Guid.CreateVersion7()}', '{a}', '{session}', 'zoom', '\x01', 'Ava', 'scheduled');
            INSERT INTO meetings.participants (id, tenant_id, session_id, display_name, first_seen_at)
              VALUES ('{Guid.CreateVersion7()}', '{a}', '{session}', 'P', now());
            INSERT INTO meetings.calendar_connections (id, tenant_id, user_id, provider, token_ref)
              VALUES ('{Guid.CreateVersion7()}', '{a}', '{user}', 'google', 'ref');
            """);

        foreach (var table in Tables)
        {
            Assert.Equal(1L, await CountAsync(a, table));
            Assert.Equal(0L, await CountAsync(b, table));
        }

        // B cannot write a row for A, nor point its own bot at A's session (composite FK).
        await Assert.ThrowsAsync<PostgresException>(() => ExecAsync(Roles.App, b, $"""
            INSERT INTO meetings.meeting_bots (id, tenant_id, session_id, platform, meeting_url_enc, bot_name, status)
              VALUES ('{Guid.CreateVersion7()}', '{a}', '{session}', 'zoom', '\x01', 'X', 'scheduled')
            """));
        await Assert.ThrowsAsync<PostgresException>(() => ExecAsync(Roles.App, b, $"""
            INSERT INTO meetings.meeting_bots (id, tenant_id, session_id, platform, meeting_url_enc, bot_name, status)
              VALUES ('{Guid.CreateVersion7()}', '{b}', '{session}', 'zoom', '\x01', 'X', 'scheduled')
            """));
        // The URL may only be missing once the bot has left.
        await Assert.ThrowsAsync<PostgresException>(() => ExecAsync(Roles.App, a, $"""
            INSERT INTO meetings.meeting_bots (id, tenant_id, session_id, platform, bot_name, status)
              VALUES ('{Guid.CreateVersion7()}', '{a}', '{session}', 'zoom', 'X', 'scheduled')
            """));
        Assert.Equal(1L, await CountAsync(a, "meetings.meeting_bots"));
    }

    [Fact]
    public async Task Migration_down_removes_the_meetings_schema_and_up_restores_it()
    {
        await using var migrator = db.CreateDb(Roles.Migrator, tenant: null);
        var all = migrator.Database.GetMigrations().ToList();
        var meetings = all.Single(m => m.EndsWith("_MeetingsSchema", StringComparison.Ordinal));
        var before = all[all.IndexOf(meetings) - 1];
        var schemaSql = "SELECT count(*) FROM pg_namespace WHERE nspname = 'meetings'";

        await migrator.GetService<IMigrator>().MigrateAsync(before);
        Assert.Equal(0L, await db.ScalarAsync<long>(schemaSql));
        Assert.Equal(1L, await db.ScalarAsync<long>("SELECT count(*) FROM pg_namespace WHERE nspname = 'core'"));

        await migrator.Database.MigrateAsync();
        Assert.Equal(1L, await db.ScalarAsync<long>(schemaSql));
        Assert.Equal(6L, await db.ScalarAsync<long>(
            "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'meetings'"));
    }

    private async Task<long> CountAsync(Guid tenant, string table)
    {
        await using var conn = new NpgsqlConnection(db.ConnectionFor(Roles.App));
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"SELECT set_config('app.tenant_id', '{tenant}', false); SELECT count(*) FROM {table}", conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        await reader.NextResultAsync();
        await reader.ReadAsync();
        return reader.GetInt64(0);
    }

    private async Task ExecAsync(string role, Guid? tenant, string sql)
    {
        await using var conn = new NpgsqlConnection(db.ConnectionFor(role));
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"SELECT set_config('app.tenant_id', '{tenant?.ToString() ?? ""}', false); {sql}", conn);
        await cmd.ExecuteNonQueryAsync();
    }
}
