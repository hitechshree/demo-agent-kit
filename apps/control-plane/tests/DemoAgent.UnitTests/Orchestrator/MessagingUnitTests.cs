extern alias orchestrator;

using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using orchestrator::DemoAgent.Orchestrator;
using orchestrator::DemoAgent.Orchestrator.Pool;
using orchestrator::DemoAgent.Orchestrator.Sessions;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace DemoAgent.UnitTests.Orchestrator;

public sealed class MessagingUnitTests
{
    private static readonly TimeSpan[] NoWait = [TimeSpan.Zero, TimeSpan.Zero];

    private sealed class CountingHandler(int failures) : IMessageHandler<WorkerHeartbeat>
    {
        public int Calls { get; private set; }

        public Task HandleAsync(WorkerHeartbeat message, CancellationToken ct)
        {
            Calls++;
            return Calls <= failures ? throw new TimeoutException("db") : Task.CompletedTask;
        }
    }

    private static (MessageDispatcher<WorkerHeartbeat> Dispatcher, CountingHandler Handler, ServiceProvider Services) Dispatcher(int failures)
    {
        var handler = new CountingHandler(failures);
        var services = new ServiceCollection().AddSingleton<IMessageHandler<WorkerHeartbeat>>(handler).BuildServiceProvider();
        return (new MessageDispatcher<WorkerHeartbeat>("q", services.GetRequiredService<IServiceScopeFactory>(), NullLogger.Instance, NoWait),
            handler, services);
    }

    private static ReadOnlyMemory<byte> Body() => MessageJson.Serialize(new WorkerHeartbeat("sha", "131", null, 1, 100, Guid.CreateVersion7(),
        "in", 1, DateTimeOffset.UtcNow, null, WorkerHeartbeatState.Ready, "w-1"));

    [Fact]
    public async Task Transient_handler_failures_are_retried()
    {
        var (dispatcher, handler, services) = Dispatcher(failures: 2);
        await using var _ = services;
        Assert.True(await dispatcher.DispatchAsync(Body(), default));
        Assert.Equal(3, handler.Calls);
    }

    [Fact]
    public async Task A_handler_that_keeps_failing_is_dead_lettered()
    {
        var (dispatcher, handler, services) = Dispatcher(failures: 10);
        await using var _ = services;
        Assert.False(await dispatcher.DispatchAsync(Body(), default));
        Assert.Equal(3, handler.Calls);
    }

    [Fact]
    public async Task Invalid_messages_are_dead_lettered_without_calling_the_handler()
    {
        var (dispatcher, handler, services) = Dispatcher(failures: 0);
        await using var _ = services;
        Assert.False(await dispatcher.DispatchAsync("{not json"u8.ToArray(), default));
        Assert.False(await dispatcher.DispatchAsync("null"u8.ToArray(), default));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task An_unreachable_broker_is_unhealthy_and_publishing_fails()
    {
        await using var connection = new RabbitMqConnection("amqp://guest:guest@127.0.0.1:1/", "tests",
            NullLogger<RabbitMqConnection>.Instance);
        var health = await new RabbitMqHealthCheck(connection).CheckHealthAsync(new HealthCheckContext());
        Assert.Equal(HealthStatus.Unhealthy, health.Status);
        await using var publisher = new RabbitMqPublisher(connection);
        await Assert.ThrowsAnyAsync<Exception>(() => publisher.PublishAsync("", "q", 1, mandatory: false, null, default));
    }

    [Fact]
    public async Task An_unreachable_database_is_unhealthy()
    {
        await using var source = Npgsql.NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Database=x;Username=x;Password=x;Timeout=2");
        var health = await new PostgresHealthCheck(source).CheckHealthAsync(new HealthCheckContext());
        Assert.Equal(HealthStatus.Unhealthy, health.Status);
    }

    private sealed class ThrowingPool : IWorkerPool
    {
        public int Sweeps { get; private set; }

        public Task<int> RemoveStaleReadyAsync(string region, CancellationToken ct)
        {
            Sweeps++;
            throw new TimeoutException("redis");
        }

        public Task<string?> TakeReadyAsync(string region, CancellationToken ct) => throw new NotSupportedException();

        public Task<long> ReadyCountAsync(string region, CancellationToken ct) => throw new NotSupportedException();

        public Task RecordAssignmentAsync(string region, WorkerAssignmentRecord assignment, CancellationToken ct) => throw new NotSupportedException();

        public Task<WorkerAssignmentRecord?> AssignmentAsync(string region, Guid sessionId, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<WorkerAssignmentRecord>> AssignmentsAsync(string region, CancellationToken ct) => throw new NotSupportedException();

        public Task RemoveAssignmentAsync(string region, Guid sessionId, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> IsAliveAsync(string workerId, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task The_sweeper_survives_a_failing_sweep_and_stops_cleanly()
    {
        var pool = new ThrowingPool();
        using var services = new ServiceCollection().AddMetrics().BuildServiceProvider();
        using var metrics = new OrchestratorMetrics(services.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>());
        using var sweeper = new PoolSweeper(pool, new FakeSessionStore(), MsOptions.Create(new OrchestratorOptions()), metrics,
            TimeProvider.System, NullLogger<PoolSweeper>.Instance);
        await sweeper.StartAsync(default);
        await Task.Delay(100);
        await sweeper.StopAsync(default);
        Assert.Equal(1, pool.Sweeps);
    }

    [Fact]
    public async Task A_sweep_error_on_one_assignment_does_not_stop_the_others()
    {
        var pool = new FakePool();
        var sessions = new FakeSessionStore();
        var clock = new ManualClock();
        using var services = new ServiceCollection().AddMetrics().BuildServiceProvider();
        using var metrics = new OrchestratorMetrics(services.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>());
        var old = clock.Now - TimeSpan.FromMinutes(5);
        var a = new WorkerAssignmentRecord(Guid.CreateVersion7(), Guid.CreateVersion7(), "a", old);
        var b = new WorkerAssignmentRecord(Guid.CreateVersion7(), Guid.CreateVersion7(), "b", old);
        pool.Assignments[a.SessionId] = a;
        pool.Assignments[b.SessionId] = b;
        var store = new FailingFirstStore(sessions);
        var sweeper = new PoolSweeper(pool, store, MsOptions.Create(new OrchestratorOptions()), metrics, clock, NullLogger<PoolSweeper>.Instance);
        await sweeper.SweepAsync(default);
        Assert.Single(sessions.Failed);
        sweeper.Dispose();
    }

    private sealed class FailingFirstStore(FakeSessionStore inner) : ISessionStore
    {
        private bool _failed;

        public Task<bool> MarkLiveAsync(Guid sessionId, string workerId, CancellationToken ct) => inner.MarkLiveAsync(sessionId, workerId, ct);

        public Task<bool> CompleteAsync(SessionCompleted completed, string workerId, CancellationToken ct) => inner.CompleteAsync(completed, workerId, ct);

        public Task<bool> FailAsync(Guid sessionId, Guid tenantId, string workerId, string endReason, CancellationToken ct)
        {
            if (!_failed)
            {
                _failed = true;
                throw new TimeoutException("db");
            }

            return inner.FailAsync(sessionId, tenantId, workerId, endReason, ct);
        }
    }
}
