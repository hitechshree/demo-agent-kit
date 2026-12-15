using DemoAgent.Core.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace DemoAgent.IntegrationTests.Database;

/// <summary>
/// A fresh database per test class on the shared <see cref="PostgresServer"/>, with the InitialSchema migration
/// applied as demoagent_migrator. Tests act as a role with SET ROLE (no role passwords). Dropped on dispose, and also
/// when setting it up fails.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, NpgsqlDataSource> _dataSources = new();
    private OpsDataSource? _ops;
    private string _adminConnection = "";

    public string DatabaseName { get; } = "da_it_" + Guid.NewGuid().ToString("N")[..12];

    /// <summary>Superuser connection to the test database.</summary>
    public string SuperuserConnection { get; private set; } = "";

    public async Task InitializeAsync()
    {
        _adminConnection = await PostgresServer.GetAdminConnectionAsync();
        await ExecuteAsync(_adminConnection, $"CREATE DATABASE {DatabaseName}");
        try
        {
            SuperuserConnection = new NpgsqlConnectionStringBuilder(_adminConnection) { Database = DatabaseName }.ConnectionString;
            await ExecuteAsync(SuperuserConnection, $"""
                CREATE EXTENSION IF NOT EXISTS vector;
                CREATE EXTENSION IF NOT EXISTS citext;
                CREATE EXTENSION IF NOT EXISTS pg_trgm;
                GRANT CONNECT ON DATABASE {DatabaseName} TO demoagent_app, demoagent_migrator, demoagent_ops;
                GRANT CREATE ON DATABASE {DatabaseName} TO demoagent_migrator;
                ALTER SCHEMA public OWNER TO demoagent_migrator;
                """);
            await using var db = CreateDb(Roles.Migrator, tenant: null);
            await db.Database.MigrateAsync();
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    public async Task DisposeAsync()
    {
        if (_ops is not null)
        {
            await _ops.DisposeAsync();
        }

        foreach (var dataSource in _dataSources.Values)
        {
            await dataSource.DisposeAsync();
        }

        NpgsqlConnection.ClearAllPools();
        await ExecuteAsync(_adminConnection, $"DROP DATABASE IF EXISTS {DatabaseName} WITH (FORCE)");
    }

    /// <summary>Connection string that acts as <paramref name="role"/> (superuser login, then SET ROLE).</summary>
    public string ConnectionFor(string role) =>
        new NpgsqlConnectionStringBuilder(SuperuserConnection) { Options = $"-c role={role}" }.ConnectionString;

    /// <summary>The ops pool, as Core.Api wires it.</summary>
    public OpsDataSource Ops => _ops ??= new OpsDataSource(
        Options.Create(new DatabaseOptions { OpsConnection = ConnectionFor(Roles.Ops) }));

    /// <summary>A DbContext as <paramref name="role"/> with the production tenant interceptor.</summary>
    public DemoAgentDb CreateDb(string role, Guid? tenant)
    {
        var dataSource = _dataSources.GetOrAdd(role, r => DatabaseRegistration.CreateDataSource(ConnectionFor(r)));
        var context = new DemoAgent.Shared.Tenancy.TenantContext();
        if (tenant is { } id)
        {
            context.Set(id);
        }

        var builder = new DbContextOptionsBuilder<DemoAgentDb>();
        DatabaseRegistration.Configure(builder, dataSource);
        builder.AddInterceptors(new DemoAgent.Shared.Data.TenantConnectionInterceptor(context));
        return new DemoAgentDb(builder.Options);
    }

    /// <summary>Runs <paramref name="sql"/> as superuser in the test database (RLS does not apply).</summary>
    public async Task<T?> ScalarAsync<T>(string sql)
    {
        await using var conn = new NpgsqlConnection(SuperuserConnection);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        var value = await cmd.ExecuteScalarAsync();
        return value is null or DBNull ? default : (T)value;
    }

    private static async Task ExecuteAsync(string connection, string sql)
    {
        await using var conn = new NpgsqlConnection(connection);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }
}

public static class Roles
{
    public const string App = "demoagent_app";
    public const string Migrator = "demoagent_migrator";
    public const string Ops = "demoagent_ops";
}
