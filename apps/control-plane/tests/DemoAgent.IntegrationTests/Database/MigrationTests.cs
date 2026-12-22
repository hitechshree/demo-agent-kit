using DemoAgent.Core.Api.Cli;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DemoAgent.IntegrationTests.Database;

/// <summary>Migration down, then the migrate and seed commands. Own database: it drops the schema.</summary>
[Trait("Category", "Integration")]
[Collection(PostgresTestGroup.Name)]
public sealed class MigrationTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    private const string SchemaCountSql =
        "SELECT count(*) FROM pg_namespace WHERE nspname IN ('core', 'knowledge', 'analytics')";

    [Fact]
    public async Task Down_removes_everything_and_the_migrate_and_seed_commands_restore_it()
    {
        await using (var migrator = db.CreateDb(Roles.Migrator, tenant: null))
        {
            await migrator.GetService<IMigrator>().MigrateAsync(Migration.InitialDatabase);
            Assert.Equal(0L, await db.ScalarAsync<long>(SchemaCountSql));
            Assert.Equal(migrator.Database.GetMigrations(), await migrator.Database.GetPendingMigrationsAsync());
        }

        await using var services = CommandServices();
        Assert.Equal(0, await DatabaseCommands.RunAsync(DatabaseCommands.Migrate, services, default));
        Assert.Equal(3L, await db.ScalarAsync<long>(SchemaCountSql));
        Assert.Equal(0, await DatabaseCommands.RunAsync(DatabaseCommands.SeedCommand, services, default));
        Assert.Equal(0, await DatabaseCommands.RunAsync(DatabaseCommands.SeedCommand, services, default));
        Assert.Equal(1L, await db.ScalarAsync<long>("SELECT count(*) FROM core.tenants"));

        await using var app = db.CreateDb(Roles.App, DevSeeder.InternalTenantId);
        Assert.Equal(13, await app.MapPages.CountAsync());
        Assert.Equal(5, await app.Features.CountAsync());
        Assert.Equal(5, await app.Playbooks.CountAsync());
        Assert.Equal(3, await app.ForbiddenRules.CountAsync());
        Assert.Equal(2, await app.Users.CountAsync());
        Assert.Equal(1, await app.Personas.CountAsync());
        var fixture = await app.TargetApps.SingleAsync();
        Assert.Equal("dev/fixture/login", fixture.CredentialRef);
        Assert.Equal(["http://fixture-app:4000/**"], fixture.UrlAllowlist);
        Assert.Equal("published", (await app.ProductMaps.SingleAsync()).Status);
    }

    [Fact]
    public async Task Map_import_format_migration_goes_down_and_up()
    {
        const string ColumnsSql = """
            SELECT count(*) FROM information_schema.columns WHERE table_schema = 'core'
              AND ((table_name = 'product_maps' AND column_name IN ('app_summary','login_url_globs','home_marker','sample_data'))
                OR (table_name = 'playbooks' AND column_name = 'key'))
            """;
        await using var migrator = db.CreateDb(Roles.Migrator, tenant: null);
        var target = migrator.GetService<IMigrator>();
        await target.MigrateAsync();
        Assert.Equal(5L, await db.ScalarAsync<long>(ColumnsSql));
        await target.MigrateAsync("20261215150612_WidgetKey");
        Assert.Equal(0L, await db.ScalarAsync<long>(ColumnsSql));
        await target.MigrateAsync();
        Assert.Equal(5L, await db.ScalarAsync<long>(ColumnsSql));
    }

    [Fact]
    public async Task Usage_migration_goes_down_and_up()
    {
        // ADR 0027: 0010_usage adds sessions.metered_at, makes the tenant allowance nullable (NULL = plan value) and lets
        // the app role update only hard_stop_at_allowance.
        const string StateSql = """
            SELECT (SELECT count(*) FROM information_schema.columns
                      WHERE table_schema = 'core' AND table_name = 'sessions' AND column_name = 'metered_at')
                || '|' || (SELECT is_nullable FROM information_schema.columns
                      WHERE table_schema = 'core' AND table_name = 'tenants' AND column_name = 'monthly_minutes_allowance')
                || '|' || has_column_privilege('demoagent_app', 'core.tenants', 'hard_stop_at_allowance', 'UPDATE')
            """;
        await using var migrator = db.CreateDb(Roles.Migrator, tenant: null);
        var target = migrator.GetService<IMigrator>();
        await target.MigrateAsync();
        Assert.Equal("1|YES|true", await db.ScalarAsync<string>(StateSql));
        await target.MigrateAsync("20261216235900_Integrations");
        Assert.Equal("0|NO|false", await db.ScalarAsync<string>(StateSql));
        await target.MigrateAsync();
        Assert.Equal("1|YES|true", await db.ScalarAsync<string>(StateSql));
    }

    [Fact]
    public async Task Tenant_admin_migration_follows_usage_and_goes_down_and_up()
    {
        // ADR 0041: 0011_tenant_admin adds tenants.status, users.status/invited_at/removed_at and the test job kinds.
        const string StateSql = """
            SELECT (SELECT count(*) FROM information_schema.columns WHERE table_schema = 'core'
                      AND ((table_name = 'tenants' AND column_name IN ('status','suspended_at'))
                        OR (table_name = 'users' AND column_name IN ('status','invited_at','removed_at'))))
                || '|' || (SELECT count(*) FROM pg_indexes WHERE schemaname = 'core' AND indexname = 'users_tenant_sso_subject')
                || '|' || (SELECT count(*) FROM pg_constraint
                      WHERE conname = 'jobs_kind_check' AND pg_get_constraintdef(oid) LIKE '%test_login%')
            """;
        await using var migrator = db.CreateDb(Roles.Migrator, tenant: null);
        var all = migrator.Database.GetMigrations().ToList();
        var index = all.FindIndex(m => m.EndsWith("_TenantAdmin", StringComparison.Ordinal));
        Assert.EndsWith("_Usage", all[index - 1], StringComparison.Ordinal);

        var target = migrator.GetService<IMigrator>();
        await target.MigrateAsync();
        Assert.Equal("5|1|1", await db.ScalarAsync<string>(StateSql));
        await target.MigrateAsync(all[index - 1]);
        Assert.Equal("0|0|0", await db.ScalarAsync<string>(StateSql));
        Assert.True(await db.ScalarAsync<bool>(
            "SELECT relforcerowsecurity FROM pg_class WHERE oid = 'core.jobs'::regclass"));
        await target.MigrateAsync();
        Assert.Equal("5|1|1", await db.ScalarAsync<string>(StateSql));
    }

    [Fact]
    public async Task Retention_partitions_migration_runs_last_and_goes_down_and_up()
    {
        // ADR 0042: 0013_retention_partitions adds core.drop_session_event_partitions, executable by the ops role only.
        const string StateSql = """
            SELECT (SELECT count(*) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
                      WHERE n.nspname = 'core' AND p.proname = 'drop_session_event_partitions')
                || '|' || COALESCE((SELECT has_function_privilege('demoagent_ops', 'core.drop_session_event_partitions(timestamptz)', 'EXECUTE')
                      || '|' || has_function_privilege('demoagent_app', 'core.drop_session_event_partitions(timestamptz)', 'EXECUTE')
                      WHERE to_regprocedure('core.drop_session_event_partitions(timestamptz)') IS NOT NULL), '-')
            """;
        await using var migrator = db.CreateDb(Roles.Migrator, tenant: null);
        var all = migrator.Database.GetMigrations().ToList();
        Assert.EndsWith("_RetentionPartitions", all[^1], StringComparison.Ordinal);

        var target = migrator.GetService<IMigrator>();
        await target.MigrateAsync();
        Assert.Equal("1|true|false", await db.ScalarAsync<string>(StateSql));
        await target.MigrateAsync(all[^2]);
        Assert.Equal("0|-", await db.ScalarAsync<string>(StateSql));
        await target.MigrateAsync();
        Assert.Equal("1|true|false", await db.ScalarAsync<string>(StateSql));
    }

    [Fact]
    public async Task A_failing_command_returns_exit_code_1_and_logs_no_connection_details()
    {
        const string secret = "s3cret-pw";
        var logs = new LogCapture();
        await using var services = Build(new Dictionary<string, string?>
        {
            ["POSTGRES_CONNECTION"] = db.ConnectionFor(Roles.App),
            ["POSTGRES_MIGRATOR_CONNECTION"] = $"Host=127.0.0.1;Port=1;Database=none;Username=someone;Password={secret};Timeout=2",
        }, logs);
        Assert.Equal(1, await DatabaseCommands.RunAsync(DatabaseCommands.Migrate, services, default));
        Assert.NotEmpty(logs.Messages);
        Assert.All(logs.Messages, m =>
        {
            Assert.DoesNotContain(secret, m, StringComparison.Ordinal);
            Assert.DoesNotContain("someone", m, StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData("prod")]
    [InlineData("staging")]
    [InlineData(null)]
    public async Task Seed_refuses_to_run_outside_local_and_dev(string? environment)
    {
        await using var services = Build(new Dictionary<string, string?>
        {
            [DatabaseCommands.DeploymentEnvironmentKey] = environment,
            ["POSTGRES_CONNECTION"] = db.ConnectionFor(Roles.App),
            ["POSTGRES_OPS_CONNECTION"] = db.ConnectionFor(Roles.Ops),
        });
        Assert.Equal(2, await DatabaseCommands.RunAsync(DatabaseCommands.SeedCommand, services, default));
    }

    private ServiceProvider CommandServices() => Build(new Dictionary<string, string?>
    {
        [DatabaseCommands.DeploymentEnvironmentKey] = "local",
        ["POSTGRES_CONNECTION"] = db.ConnectionFor(Roles.App),
        ["POSTGRES_MIGRATOR_CONNECTION"] = db.ConnectionFor(Roles.Migrator),
        ["POSTGRES_OPS_CONNECTION"] = db.ConnectionFor(Roles.Ops),
    });

    /// <summary>The same registrations as Program.cs.</summary>
    private static ServiceProvider Build(Dictionary<string, string?> settings, LogCapture? logs = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection().AddSingleton<IConfiguration>(config);
        services.AddLogging(b =>
        {
            if (logs is not null)
            {
                b.AddProvider(logs);
            }
        });
        services.AddDemoAgentDatabase(config);
        services.AddSingleton<OpsDataSource>();
        services.AddSingleton<SessionEventPartitions>();
        services.AddSingleton<TenantProvisioner>();
        services.AddScoped<DevSeeder>();
        return services.BuildServiceProvider();
    }

    private sealed class LogCapture : ILoggerProvider, ILogger
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Enqueue(formatter(state, exception) + " " + exception);

        public void Dispose()
        {
        }
    }
}
