using Microsoft.EntityFrameworkCore;

namespace DemoAgent.IntegrationTests.Database;

/// <summary>The migrated schema: RLS on every tenant table, EF model matches the SQL, no pending migrations.</summary>
[Trait("Category", "Integration")]
[Collection(PostgresTestGroup.Name)]
public sealed class SchemaTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    private const string TenantTablesSql = """
        SELECT string_agg(c.table_schema || '.' || c.table_name, ',' ORDER BY 1)
        FROM information_schema.columns c
        JOIN pg_class k ON k.relname = c.table_name
        JOIN pg_namespace n ON n.oid = k.relnamespace AND n.nspname = c.table_schema
        WHERE c.table_schema IN ('core', 'knowledge', 'analytics') AND c.column_name = 'tenant_id' AND NOT k.relispartition
        """;

    [Fact]
    public async Task Every_tenant_table_has_forced_rls_and_a_tenant_policy()
    {
        var tables = (await db.ScalarAsync<string>(TenantTablesSql))!.Split(',');
        Assert.Equal(23, tables.Length); // + core.jobs (ADR 0031), knowledge.decks, knowledge.deck_slides (ADR 0032), core.oauth_states, core.integration_deliveries (ADR 0026)
        foreach (var table in tables.Append("core.tenants"))
        {
            var ok = await db.ScalarAsync<bool>($"""
                SELECT k.relrowsecurity AND k.relforcerowsecurity
                   AND EXISTS (SELECT FROM pg_policies p WHERE p.schemaname || '.' || p.tablename = '{table}'
                               AND p.qual LIKE '%app.tenant_id%' AND p.with_check LIKE '%app.tenant_id%')
                FROM pg_class k WHERE k.oid = '{table}'::regclass
                """);
            Assert.True(ok, $"{table}: RLS not enabled, not forced, or no tenant policy");
        }
    }

    [Fact]
    public async Task Ef_model_columns_match_the_database()
    {
        await using var context = db.CreateDb(Roles.Migrator, tenant: null);
        var dbColumns = (await db.ScalarAsync<string>("""
            SELECT string_agg(table_schema || '.' || table_name || '.' || column_name, ',')
            FROM information_schema.columns c
            JOIN pg_class k ON k.relname = c.table_name AND NOT k.relispartition
            JOIN pg_namespace n ON n.oid = k.relnamespace AND n.nspname = c.table_schema
            WHERE table_schema IN ('core', 'knowledge')
            """))!.Split(',').ToHashSet(StringComparer.Ordinal);
        var modelColumns = context.Model.GetEntityTypes()
            .SelectMany(e =>
            {
                var table = Microsoft.EntityFrameworkCore.Metadata.StoreObjectIdentifier.Table(e.GetTableName()!, e.GetSchema());
                return e.GetProperties().Select(p => $"{e.GetSchema()}.{e.GetTableName()}.{p.GetColumnName(table)}");
            })
            .ToHashSet(StringComparer.Ordinal);

        Assert.Empty(modelColumns.Except(dbColumns));
        Assert.Empty(dbColumns.Except(modelColumns));
    }

    [Fact]
    public async Task No_pending_migrations_after_migrate()
    {
        await using var context = db.CreateDb(Roles.Migrator, tenant: null);
        Assert.Empty(await context.Database.GetPendingMigrationsAsync());
        Assert.Equal(context.Database.GetMigrations(), await context.Database.GetAppliedMigrationsAsync());
    }

    [Fact]
    public async Task Audit_log_is_append_only_for_the_app_role()
    {
        foreach (var privilege in new[] { "UPDATE", "DELETE" })
        {
            var has = await db.ScalarAsync<bool>($"SELECT has_table_privilege('{Roles.App}', 'core.audit_log', '{privilege}')");
            Assert.False(has, privilege);
        }

        Assert.True(await db.ScalarAsync<bool>($"SELECT has_table_privilege('{Roles.App}', 'core.audit_log', 'INSERT')"));
    }
}
