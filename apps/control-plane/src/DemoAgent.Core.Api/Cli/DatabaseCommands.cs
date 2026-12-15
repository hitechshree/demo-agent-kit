using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DemoAgent.Core.Api.Cli;

/// <summary><c>migrate</c> and <c>seed</c> (Makefile targets). Run instead of the web host and exit.</summary>
internal static partial class DatabaseCommands
{
    public const string Migrate = "migrate";
    public const string SeedCommand = "seed";

    public static bool IsCommand(string[] args) =>
        args.Length > 0 && args[0] is Migrate or SeedCommand;

    /// <summary>
    /// Configuration key holding the deployment ENVIRONMENT (07-infra-config.md). Not "ENVIRONMENT" itself: ASP.NET Core
    /// maps ASPNETCORE_ENVIRONMENT to that key, so it would read "Development" from launchSettings.
    /// </summary>
    public const string DeploymentEnvironmentKey = DemoAgent.Shared.Hosting.DeploymentEnvironment.Key;

    /// <summary>Values of ENVIRONMENT where the dev seed may run.</summary>
    private static readonly string[] SeedEnvironments = ["local", "dev"];

    public static async Task<int> RunAsync(string command, IServiceProvider services, CancellationToken ct)
    {
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("DemoAgent.Core.Api.Cli");
        try
        {
            return command switch
            {
                Migrate => await MigrateAsync(services, logger, ct).ConfigureAwait(false),
                _ => await SeedAsync(services, logger, ct).ConfigureAwait(false),
            };
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Type and SQLSTATE only: driver messages can name the host, port or user (hard rule 12).
            LogFailed(logger, command, ex.GetType().Name, (ex as Npgsql.PostgresException)?.SqlState ?? "-");
            return 1;
        }
    }

    private static async Task<int> MigrateAsync(IServiceProvider services, ILogger logger, CancellationToken ct)
    {
        var options = services.GetRequiredService<IOptions<DatabaseOptions>>().Value;
        await using var dataSource = DatabaseRegistration.CreateDataSource(options.MigratorConnection);
        var builder = new DbContextOptionsBuilder<DemoAgentDb>();
        DatabaseRegistration.Configure(builder, dataSource);
        await using var db = new DemoAgentDb(builder.Options);
        var pending = (await db.Database.GetPendingMigrationsAsync(ct).ConfigureAwait(false)).ToList();
        await db.Database.MigrateAsync(ct).ConfigureAwait(false);
        LogMigrated(logger, pending.Count, pending);
        if (!string.IsNullOrWhiteSpace(options.OpsConnection))
        {
            var created = await services.GetRequiredService<SessionEventPartitions>().EnsureAsync(ct).ConfigureAwait(false);
            LogPartitions(logger, created);
        }

        return 0;
    }

    private static async Task<int> SeedAsync(IServiceProvider services, ILogger logger, CancellationToken ct)
    {
        var environment = services.GetRequiredService<IConfiguration>()[DeploymentEnvironmentKey] ?? "";
        if (!SeedEnvironments.Contains(environment, StringComparer.OrdinalIgnoreCase))
        {
            LogSeedRefused(logger, environment);
            return 2;
        }

        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<DevSeeder>().SeedAsync(ct).ConfigureAwait(false);
        return 0;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Applied {Count} migration(s): {Names}")]
    private static partial void LogMigrated(ILogger logger, int count, IReadOnlyList<string> names);

    [LoggerMessage(Level = LogLevel.Information, Message = "session_events partitions created: {Created}")]
    private static partial void LogPartitions(ILogger logger, int created);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Command} failed: {Error} (SQLSTATE {SqlState})")]
    private static partial void LogFailed(ILogger logger, string command, string error, string sqlState);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "seed refused: ENVIRONMENT is '{Environment}'; the dev seed runs only in local or dev")]
    private static partial void LogSeedRefused(ILogger logger, string environment);
}
