using DemoAgent.IntegrationTests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace DemoAgent.IntegrationTests.Meetings;

/// <summary>Migration 0008 (task 2.5): forced RLS on the new tables, and down then up.</summary>
[Trait("Category", "Integration")]
[Collection(PostgresTestGroup.Name)]
public sealed class MeetingEntryPointsSchemaTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    private static readonly string[] Tables =
        ["meetings.calendar_events", "meetings.entry_settings", "meetings.bot_status_subscriptions"];

    [Fact]
    public async Task New_tables_have_forced_rls_and_a_tenant_policy()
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
    public async Task Migration_down_removes_the_entry_point_tables_and_columns_and_up_restores_them()
    {
        await using var migrator = db.CreateDb(Roles.Migrator, tenant: null);
        var all = migrator.Database.GetMigrations().ToList();
        var entry = all.Single(m => m.EndsWith("_MeetingEntryPoints", StringComparison.Ordinal));
        const string columns = """
            SELECT count(*) FROM information_schema.columns
            WHERE table_schema = 'meetings' AND ((table_name = 'meeting_bots' AND column_name IN ('source','title'))
               OR (table_name = 'calendar_connections' AND column_name IN ('app_id','status','last_synced_at','last_error')))
            """;
        const string tables = "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'meetings'";

        await migrator.GetService<IMigrator>().MigrateAsync(all[all.IndexOf(entry) - 1]);
        Assert.Equal(3L, await db.ScalarAsync<long>(tables));
        Assert.Equal(0L, await db.ScalarAsync<long>(columns));

        await migrator.Database.MigrateAsync();
        Assert.Equal(6L, await db.ScalarAsync<long>(tables));
        Assert.Equal(6L, await db.ScalarAsync<long>(columns));
    }
}
