extern alias ingestion;
using DemoAgent.IntegrationTests.Database;
using ingestion::DemoAgent.Ingestion.DocAi;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace DemoAgent.IntegrationTests.Ingestion;

/// <summary>Per-tenant monthly page cap of the Sarvam document parser (ADR 0037) on core.usage_monthly, and migration 0005.</summary>
[Trait("Category", "Integration")]
[Collection(PostgresTestGroup.Name)]
public sealed class DocParseUsageStoreTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    private async Task<Guid> TenantAsync()
    {
        var id = Guid.CreateVersion7();
        await using var conn = new NpgsqlConnection(db.ConnectionFor(Roles.Ops));
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"INSERT INTO core.tenants (id, name, slug) VALUES ('{id}', 'Tenant T', 't-{id.ToString("N")[..12]}')", conn);
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    [Fact]
    public async Task Reservations_add_up_per_tenant_and_month_and_stop_at_the_cap()
    {
        var a = await TenantAsync();
        var b = await TenantAsync();
        await using var dataSource = NpgsqlDataSource.Create(db.ConnectionFor(Roles.App));
        var store = new NpgsqlDocParseUsageStore(dataSource, TimeProvider.System);

        Assert.True(await store.TryReserveAsync(a, 6, 10, default));
        Assert.True(await store.TryReserveAsync(a, 4, 10, default));
        Assert.False(await store.TryReserveAsync(a, 1, 10, default));
        Assert.False(await store.TryReserveAsync(b, 11, 10, default));
        Assert.True(await store.TryReserveAsync(b, 3, 10, default));
        await store.AddAsync(a, 2, default);
        await store.AddAsync(b, 0, default);

        Assert.Equal(12, await db.ScalarAsync<int>($"SELECT doc_parse_pages FROM core.usage_monthly WHERE tenant_id = '{a}'"));
        Assert.Equal(3, await db.ScalarAsync<int>($"SELECT doc_parse_pages FROM core.usage_monthly WHERE tenant_id = '{b}'"));
        Assert.Equal(0m, await db.ScalarAsync<decimal>($"SELECT minutes FROM core.usage_monthly WHERE tenant_id = '{a}'"));
    }

    [Fact]
    public async Task Concurrent_reservations_never_pass_the_cap()
    {
        var a = await TenantAsync();
        await using var dataSource = NpgsqlDataSource.Create(db.ConnectionFor(Roles.App));
        var store = new NpgsqlDocParseUsageStore(dataSource, TimeProvider.System);

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => store.TryReserveAsync(a, 3, 10, default)));

        Assert.Equal(3, results.Count(r => r));
        Assert.Equal(9, await db.ScalarAsync<int>($"SELECT doc_parse_pages FROM core.usage_monthly WHERE tenant_id = '{a}'"));
    }

    [Fact]
    public async Task Migration_down_drops_the_column_and_up_restores_it()
    {
        await using var migrator = db.CreateDb(Roles.Migrator, tenant: null);
        var all = migrator.Database.GetMigrations().ToList();
        var usage = all.Single(m => m.EndsWith("_DocParseUsage", StringComparison.Ordinal));
        var column = "SELECT count(*) FROM information_schema.columns WHERE table_schema = 'core' AND table_name = 'usage_monthly' AND column_name = 'doc_parse_pages'";

        await migrator.GetService<IMigrator>().MigrateAsync(all[all.IndexOf(usage) - 1]);
        Assert.Equal(0L, await db.ScalarAsync<long>(column));

        await migrator.Database.MigrateAsync();
        Assert.Equal(1L, await db.ScalarAsync<long>(column));
    }
}
