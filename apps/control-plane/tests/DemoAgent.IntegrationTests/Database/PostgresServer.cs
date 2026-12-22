using Npgsql;
using Testcontainers.PostgreSql;

namespace DemoAgent.IntegrationTests.Database;

/// <summary>
/// One PostgreSQL server per test run: TEST_POSTGRES_ADMIN_CONNECTION (a superuser connection, for machines without
/// Docker) or else one pgvector container. The three roles of 02-database.md section 1 are created once, under an
/// advisory lock so parallel test runs against the same server do not collide.
/// </summary>
internal static class PostgresServer
{
    public const string AdminConnectionVariable = "TEST_POSTGRES_ADMIN_CONNECTION";
    private const string Image = "pgvector/pgvector:0.8.1-pg16";

    private static readonly Lazy<Task<string>> AdminConnection = new(StartAsync);

    /// <summary>Superuser connection to the server's maintenance database.</summary>
    public static Task<string> GetAdminConnectionAsync() => AdminConnection.Value;

    private static async Task<string> StartAsync()
    {
        var connection = Environment.GetEnvironmentVariable(AdminConnectionVariable);
        if (string.IsNullOrWhiteSpace(connection))
        {
            // Disposed by Testcontainers' resource reaper when the test process exits.
            var container = new PostgreSqlBuilder(Image).Build();
            await container.StartAsync();
            connection = container.GetConnectionString();
        }

        await using var conn = new NpgsqlConnection(connection);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(RolesSql, conn);
        await cmd.ExecuteNonQueryAsync();
        return connection;
    }

    private const string RolesSql = """
        SELECT pg_advisory_lock(hashtext('demoagent integration test roles'));
        DO $$
        BEGIN
          IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'demoagent_app') THEN
            CREATE ROLE demoagent_app NOLOGIN NOBYPASSRLS;
          END IF;
          IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'demoagent_migrator') THEN
            CREATE ROLE demoagent_migrator NOLOGIN NOBYPASSRLS;
          END IF;
          IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'demoagent_ops') THEN
            CREATE ROLE demoagent_ops NOLOGIN BYPASSRLS;
          END IF;
        END $$;
        SELECT pg_advisory_unlock(hashtext('demoagent integration test roles'));
        """;
}

/// <summary>Database test classes run one at a time: they share one server and CREATE DATABASE copies template1.</summary>
[CollectionDefinition(Name)]
public sealed class PostgresTestGroup
{
    public const string Name = "Postgres";
}
