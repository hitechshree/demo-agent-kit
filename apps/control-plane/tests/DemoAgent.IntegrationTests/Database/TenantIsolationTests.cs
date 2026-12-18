using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Core.Api.Seed;
using DemoAgent.Shared.Tenancy;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace DemoAgent.IntegrationTests.Database;

/// <summary>Hard rule 7: the app role sees and writes only the tenant set on the connection.</summary>
[Trait("Category", "Integration")]
[Collection(PostgresTestGroup.Name)]
public sealed class TenantIsolationTests(TwoTenantsFixture tenants) : IClassFixture<TwoTenantsFixture>
{
    private static readonly Guid TenantA = DevSeeder.InternalTenantId;
    private readonly PostgresFixture _db = tenants.Db;
    private readonly Guid _tenantB = tenants.TenantB;
    private readonly TwoTenantsFixture _tenants = tenants;

    [Fact]
    public async Task App_role_sees_no_row_of_another_tenant_in_any_table()
    {
        var tables = (await _db.ScalarAsync<string>("""
            SELECT string_agg(table_schema || '.' || table_name, ',')
            FROM information_schema.columns c
            JOIN pg_class k ON k.relname = c.table_name AND NOT k.relispartition
            JOIN pg_namespace n ON n.oid = k.relnamespace AND n.nspname = c.table_schema
            WHERE table_schema IN ('core', 'knowledge', 'analytics') AND column_name = 'tenant_id'
            """))!.Split(',');
        Assert.Equal(23, tables.Length); // + core.jobs (ADR 0031), knowledge.decks, knowledge.deck_slides (ADR 0032), core.oauth_states, core.integration_deliveries (ADR 0026)
        await using var conn = await OpenAsAppAsync(TenantA);
        foreach (var table in tables)
        {
            var present = await _db.ScalarAsync<long>($"SELECT count(*) FROM {table} WHERE tenant_id = '{_tenantB}'");
            Assert.True(present > 0, $"{table}: the fixture has no row of tenant B, so the check would prove nothing");
            var foreign = await CountAsync(conn, $"SELECT count(*) FROM {table} WHERE tenant_id <> '{TenantA}'");
            Assert.True(foreign == 0, $"{table}: {foreign} rows of another tenant visible");
        }

        Assert.Equal(0, await CountAsync(conn, $"SELECT count(*) FROM core.tenants WHERE id <> '{TenantA}'"));
        Assert.Equal(1, await CountAsync(conn, "SELECT count(*) FROM core.tenants"));
    }

    [Fact]
    public async Task Each_tenant_sees_its_own_rows()
    {
        await using var a = await OpenAsAppAsync(TenantA);
        await using var b = await OpenAsAppAsync(_tenantB);
        Assert.Equal(1, await CountAsync(a, "SELECT count(*) FROM core.target_apps"));
        Assert.Equal(1, await CountAsync(b, "SELECT count(*) FROM core.target_apps"));
        Assert.Equal(0, await CountAsync(a, "SELECT count(*) FROM core.sessions"));
        Assert.Equal(1, await CountAsync(b, "SELECT count(*) FROM core.sessions"));
        Assert.Equal(1, await CountAsync(b, "SELECT count(*) FROM core.session_events"));
        Assert.True(await CountAsync(a, "SELECT count(*) FROM core.playbooks") == 5);
        Assert.Equal(1, await CountAsync(b, "SELECT count(*) FROM core.playbooks"));
    }

    [Fact]
    public async Task Interceptor_isolates_consecutive_scopes_on_one_pooled_connection()
    {
        var pooled = new NpgsqlConnectionStringBuilder(_db.ConnectionFor(Roles.App)) { MaxPoolSize = 1 }.ConnectionString;
        await using var dataSource = Core.Api.Data.DatabaseRegistration.CreateDataSource(pooled);
        foreach (var (tenant, appName) in new[] { (TenantA, "Fixture App"), (_tenantB, "Other App"), (TenantA, "Fixture App") })
        {
            await using var scope = Scoped(dataSource, tenant);
            Assert.Equal(appName, (await scope.TargetApps.SingleAsync()).Name);
            Assert.Equal(tenant, (await scope.Tenants.SingleAsync()).Id);
        }
    }

    [Fact]
    public async Task References_to_another_tenants_rows_are_rejected()
    {
        await using var context = _db.CreateDb(Roles.App, TenantA);
        context.MapPages.Add(new MapPage
        {
            Id = Guid.CreateVersion7(), TenantId = TenantA, MapId = _tenants.MapB, PageKey = "x", UrlPattern = "/",
            Title = "t", Purpose = "p",
        });
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, (ex.InnerException as PostgresException)?.SqlState);

        context.ChangeTracker.Clear();
        context.SessionEvents.Add(new SessionEvent
        {
            Id = Guid.CreateVersion7(), TenantId = TenantA, SessionId = _tenants.SessionB, Ts = DateTimeOffset.UtcNow,
            Type = "x", Actor = "system", Payload = System.Text.Json.JsonDocument.Parse("{}"),
        });
        ex = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, (ex.InnerException as PostgresException)?.SqlState);
    }

    [Fact]
    public async Task App_role_cannot_create_or_delete_tenants_or_change_their_plan()
    {
        await using var conn = await OpenAsAppAsync(TenantA);
        await using var tx = await conn.BeginTransactionAsync();
        Assert.Equal(1, await ExecuteAsync(conn, "UPDATE core.tenants SET name = 'Renamed'"));
        await tx.RollbackAsync();
        foreach (var sql in new[]
        {
            $"INSERT INTO core.tenants (id, name, slug) VALUES ('{TenantA}', 'x', 'xyz')",
            "DELETE FROM core.tenants",
            "UPDATE core.tenants SET plan = 'enterprise'",
        })
        {
            var ex = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(conn, sql));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, ex.SqlState);
        }
    }

    [Fact]
    public async Task Audit_log_rows_cannot_be_changed_even_by_the_owner()
    {
        await using var app = await OpenAsAppAsync(_tenantB);
        var denied = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(app, "DELETE FROM core.audit_log"));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);

        await using var owner = new NpgsqlConnection(_db.ConnectionFor(Roles.Migrator));
        await owner.OpenAsync();
        await ExecuteAsync(owner, $"SELECT set_config('app.tenant_id', '{_tenantB}', false)");
        foreach (var sql in new[] { "UPDATE core.audit_log SET action = 'x'", "DELETE FROM core.audit_log",
                     "TRUNCATE core.audit_log" })
        {
            var ex = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(owner, sql));
            Assert.Contains("append-only", ex.MessageText, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Writing_a_row_for_another_tenant_is_rejected()
    {
        await using var context = _db.CreateDb(Roles.App, TenantA);
        context.Visitors.Add(new Visitor { Id = Guid.CreateVersion7(), TenantId = _tenantB });
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        Assert.Contains("row-level security", ex.InnerException?.Message ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task Updates_and_deletes_cannot_reach_another_tenant()
    {
        await using var conn = await OpenAsAppAsync(TenantA);
        await using var tx = await conn.BeginTransactionAsync();
        Assert.Equal(1, await ExecuteAsync(conn, "UPDATE core.target_apps SET name = 'x'"));
        Assert.Equal(0, await ExecuteAsync(conn, $"DELETE FROM core.sessions WHERE tenant_id = '{_tenantB}'"));
        await tx.RollbackAsync();
        await using var b = await OpenAsAppAsync(_tenantB);
        Assert.Equal(1, await CountAsync(b, "SELECT count(*) FROM core.target_apps WHERE name = 'Other App'"));
    }

    [Fact]
    public async Task Without_a_tenant_the_app_role_fails_closed()
    {
        await using var conn = new NpgsqlConnection(_db.ConnectionFor(Roles.App));
        await conn.OpenAsync();
        await Assert.ThrowsAsync<PostgresException>(() => CountAsync(conn, "SELECT count(*) FROM core.target_apps"));

        await using var context = _db.CreateDb(Roles.App, tenant: null);
        await Assert.ThrowsAsync<PostgresException>(() => context.TargetApps.CountAsync());
    }

    [Fact]
    public async Task Tenant_setting_does_not_leak_to_the_next_pooled_connection()
    {
        var pooled = new NpgsqlConnectionStringBuilder(_db.ConnectionFor(Roles.App)) { MaxPoolSize = 1 }.ConnectionString;
        await using var dataSource = Core.Api.Data.DatabaseRegistration.CreateDataSource(pooled);
        var context = new TenantContext();
        context.Set(TenantA);
        var withTenant = new DbContextOptionsBuilder<Core.Api.Data.DemoAgentDb>();
        Core.Api.Data.DatabaseRegistration.Configure(withTenant, dataSource);
        withTenant.AddInterceptors(new Shared.Data.TenantConnectionInterceptor(context));
        await using (var first = new Core.Api.Data.DemoAgentDb(withTenant.Options))
        {
            Assert.Equal(1, await first.TargetApps.CountAsync());
        }

        await using var conn = await dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT coalesce(current_setting('app.tenant_id', true), '')", conn);
        Assert.Equal("", await cmd.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Ops_role_bypasses_rls_for_cross_tenant_jobs()
    {
        await using var conn = new NpgsqlConnection(_db.ConnectionFor(Roles.Ops));
        await conn.OpenAsync();
        Assert.Equal(2, await CountAsync(conn, "SELECT count(*) FROM core.target_apps"));
    }

    private static Core.Api.Data.DemoAgentDb Scoped(NpgsqlDataSource dataSource, Guid tenant)
    {
        var context = new TenantContext();
        context.Set(tenant);
        var builder = new DbContextOptionsBuilder<Core.Api.Data.DemoAgentDb>();
        Core.Api.Data.DatabaseRegistration.Configure(builder, dataSource);
        builder.AddInterceptors(new Shared.Data.TenantConnectionInterceptor(context));
        return new Core.Api.Data.DemoAgentDb(builder.Options);
    }

    private async Task<NpgsqlConnection> OpenAsAppAsync(Guid tenant)
    {
        var conn = new NpgsqlConnection(_db.ConnectionFor(Roles.App));
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"SELECT set_config('app.tenant_id', '{tenant}', false)", conn);
        await cmd.ExecuteNonQueryAsync();
        return conn;
    }

    private static async Task<long> CountAsync(NpgsqlConnection conn, string sql)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task<int> ExecuteAsync(NpgsqlConnection conn, string sql)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        return await cmd.ExecuteNonQueryAsync();
    }
}
