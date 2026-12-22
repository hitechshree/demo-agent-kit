using DemoAgent.Core.Api.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace DemoAgent.IntegrationTests.Database;

/// <summary>Monthly session_events partitions: created ahead, idempotent, ops-only, not readable directly.</summary>
[Trait("Category", "Integration")]
[Collection(PostgresTestGroup.Name)]
public sealed class PartitionTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    private static string PartitionName(DateTime month) => $"session_events_{month:yyyy_MM}";

    [Fact]
    public async Task Migration_creates_current_and_next_two_months()
    {
        var now = DateTime.UtcNow;
        var first = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i <= SessionEventPartitions.MonthsAhead; i++)
        {
            var name = PartitionName(first.AddMonths(i));
            Assert.True(await db.ScalarAsync<bool>($"SELECT to_regclass('core.{name}') IS NOT NULL"), name);
        }
    }

    [Fact]
    public async Task Ensure_is_idempotent_and_extends_the_horizon()
    {
        await using var ops = new NpgsqlConnection(db.ConnectionFor(Roles.Ops));
        await ops.OpenAsync();
        await using var again = new NpgsqlCommand("SELECT core.ensure_session_event_partitions(2)", ops);
        Assert.Equal(0, (int)(await again.ExecuteScalarAsync())!);
        await using var further = new NpgsqlCommand("SELECT core.ensure_session_event_partitions(4)", ops);
        Assert.Equal(2, (int)(await further.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task SessionEventPartitions_runs_as_ops()
    {
        Assert.Equal(0, await new SessionEventPartitions(db.Ops).EnsureAsync(default));
    }

    [Fact]
    public async Task Maintenance_service_ensures_partitions()
    {
        var logger = new CapturingLogger();
        await RunServiceAsync(new SessionEventPartitions(db.Ops), logger, minMessages: 1);
        Assert.Contains(logger.Messages, m => m.Level == LogLevel.Information && m.Text.Contains("created 0", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Maintenance_service_keeps_retrying_and_logs_no_connection_details()
    {
        const string secret = "s3cret-pw";
        var logger = new CapturingLogger();
        await using var ops = new OpsDataSource(Options.Create(new DatabaseOptions
        {
            OpsConnection = $"Host=127.0.0.1;Port=1;Database=none;Username=someone;Password={secret};Timeout=2",
        }));
        await RunServiceAsync(new SessionEventPartitions(ops), logger, minMessages: 2);

        var errors = logger.Messages.Where(m => m.Level == LogLevel.Error).ToList();
        Assert.True(errors.Count >= 2, "the service stopped after the first failure");
        Assert.All(errors, m =>
        {
            Assert.DoesNotContain(secret, m.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("someone", m.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("127.0.0.1", m.Text, StringComparison.Ordinal);
        });
    }

    private static async Task RunServiceAsync(SessionEventPartitions partitions, CapturingLogger logger, int minMessages)
    {
        using var service = new PartitionMaintenanceService(partitions, logger, TimeSpan.FromMilliseconds(20));
        await service.StartAsync(default);
        for (var i = 0; i < 600 && logger.Messages.Count < minMessages; i++)
        {
            await Task.Delay(50);
        }

        await service.StopAsync(default);
    }

    private sealed class CapturingLogger : ILogger<PartitionMaintenanceService>
    {
        public System.Collections.Concurrent.ConcurrentQueue<(LogLevel Level, string Text)> Messages { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Enqueue((logLevel, formatter(state, exception)));
    }

    [Fact]
    public async Task App_role_cannot_create_partitions_or_read_them_directly()
    {
        await using var app = new NpgsqlConnection(db.ConnectionFor(Roles.App));
        await app.OpenAsync();
        await using var create = new NpgsqlCommand("SELECT core.ensure_session_event_partitions(2)", app);
        var denied = await Assert.ThrowsAsync<PostgresException>(() => create.ExecuteScalarAsync());
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);

        var now = DateTime.UtcNow;
        var current = PartitionName(new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc));
        await using var direct = new NpgsqlCommand($"SELECT count(*) FROM core.{current}", app);
        denied = await Assert.ThrowsAsync<PostgresException>(() => direct.ExecuteScalarAsync());
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
    }
}
