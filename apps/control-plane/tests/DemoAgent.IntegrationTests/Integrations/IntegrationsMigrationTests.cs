using DemoAgent.IntegrationTests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace DemoAgent.IntegrationTests.Integrations;

/// <summary>Migration 0009 (task 3.3, ADR 0026): it is the last migration, and it goes down and up cleanly.</summary>
[Trait("Category", "Integration")]
[Collection(PostgresTestGroup.Name)]
public sealed class IntegrationsMigrationTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    private const string TablesSql = """
        SELECT count(*) FROM information_schema.tables
        WHERE table_schema = 'core' AND table_name IN ('oauth_states', 'integration_deliveries')
        """;

    private const string ColumnsSql = """
        SELECT count(*) FROM information_schema.columns
        WHERE table_schema = 'core' AND ((table_name = 'personas' AND column_name = 'booking_provider')
           OR (table_name = 'integrations' AND column_name = 'updated_at'))
        """;

    private const string IndexSql = """
        SELECT count(*) FROM pg_indexes WHERE schemaname = 'core' AND indexname = 'integrations_one_crm_per_type'
        """;

    [Fact]
    public async Task Integrations_migration_sorts_after_meeting_entry_points()
    {
        await using var migrator = db.CreateDb(Roles.Migrator, tenant: null);
        var all = migrator.Database.GetMigrations().ToList();
        var integrations = all.IndexOf(all.Single(m => m.EndsWith("_Integrations", StringComparison.Ordinal)));
        var entryPoints = all.IndexOf(all.Single(m => m.EndsWith("_MeetingEntryPoints", StringComparison.Ordinal)));
        Assert.True(integrations > entryPoints);
    }

    [Fact]
    public async Task Migration_down_removes_the_integration_tables_and_columns_and_up_restores_them()
    {
        await using var migrator = db.CreateDb(Roles.Migrator, tenant: null);
        var all = migrator.Database.GetMigrations().ToList();
        var integrations = all.Single(m => m.EndsWith("_Integrations", StringComparison.Ordinal));

        await migrator.GetService<IMigrator>().MigrateAsync(all[all.IndexOf(integrations) - 1]);
        Assert.Equal(0L, await db.ScalarAsync<long>(TablesSql));
        Assert.Equal(0L, await db.ScalarAsync<long>(ColumnsSql));
        Assert.Equal(0L, await db.ScalarAsync<long>(IndexSql));

        await migrator.Database.MigrateAsync();
        Assert.Equal(2L, await db.ScalarAsync<long>(TablesSql));
        Assert.Equal(2L, await db.ScalarAsync<long>(ColumnsSql));
        Assert.Equal(1L, await db.ScalarAsync<long>(IndexSql));
        Assert.True(await db.ScalarAsync<bool>("""
            SELECT bool_and(k.relrowsecurity AND k.relforcerowsecurity) FROM pg_class k
            WHERE k.oid IN ('core.oauth_states'::regclass, 'core.integration_deliveries'::regclass)
            """));
    }
}
