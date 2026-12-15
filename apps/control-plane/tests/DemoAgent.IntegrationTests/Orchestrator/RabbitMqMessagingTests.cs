using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using Testcontainers.RabbitMq;

namespace DemoAgent.IntegrationTests.Orchestrator;

/// <summary>
/// Publisher confirms, mandatory returns and the consumer against RabbitMQ: TEST_RABBITMQ_CONNECTION (amqp URL) when
/// set, otherwise Testcontainers (needs Docker). Category RabbitMq so machines without either can exclude it.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "RabbitMq")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "Disposed in IAsyncLifetime.DisposeAsync.")]
public sealed class RabbitMqMessagingTests : IAsyncLifetime
{
    private RabbitMqContainer? _container;
    private RabbitMqConnection? _connection;

    private RabbitMqConnection Connection => _connection ?? throw new InvalidOperationException("Not initialised.");

    public async Task InitializeAsync()
    {
        var url = Environment.GetEnvironmentVariable("TEST_RABBITMQ_CONNECTION");
        if (string.IsNullOrWhiteSpace(url))
        {
            _container = new RabbitMqBuilder("rabbitmq:3.13-alpine").Build();
            await _container.StartAsync();
            url = _container.GetConnectionString();
        }

        _connection = new RabbitMqConnection(url, "tests", NullLogger<RabbitMqConnection>.Instance);
    }

    public async Task DisposeAsync()
    {
        if (_connection is not null)
        {
            await _connection.DisposeAsync();
        }

        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    private static WorkerHeartbeat Heartbeat(Guid session) => new("sha", "131", null, 1, 100, Guid.CreateVersion7(), "in", 1,
        DateTimeOffset.UtcNow, session, WorkerHeartbeatState.Busy, "w-1");

    [Fact]
    public async Task An_unroutable_mandatory_message_is_reported()
    {
        await using var publisher = new RabbitMqPublisher(Connection);
        Assert.False(await publisher.PublishAsync(string.Empty, "worker.nobody-" + Guid.NewGuid().ToString("N"),
            Heartbeat(Guid.CreateVersion7()), mandatory: true, null, default));
    }

    [Fact]
    public async Task Published_messages_reach_the_handler()
    {
        var queue = "test." + Guid.NewGuid().ToString("N");
        var conn = await Connection.GetAsync(default);
        await using (var channel = await conn.CreateChannelAsync())
        {
            await channel.QueueDeclareAsync(queue, durable: false, exclusive: false, autoDelete: true);
        }

        var handler = new RecordingHandler();
        await using var services = new ServiceCollection().AddSingleton<IMessageHandler<WorkerHeartbeat>>(handler).BuildServiceProvider();
        using var consumer = new RabbitMqConsumer<WorkerHeartbeat>(queue, Connection, services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<RabbitMqConsumer<WorkerHeartbeat>>.Instance);
        await consumer.StartAsync(default);
        await using var publisher = new RabbitMqPublisher(Connection);
        var session = Guid.CreateVersion7();

        Assert.True(await publisher.PublishAsync(string.Empty, queue, Heartbeat(session), mandatory: true, TimeSpan.FromSeconds(30), default));

        var received = await handler.Received.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(session, received.SessionId);
        await consumer.StopAsync(default);
    }

    private sealed class RecordingHandler : IMessageHandler<WorkerHeartbeat>
    {
        public TaskCompletionSource<WorkerHeartbeat> Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task HandleAsync(WorkerHeartbeat message, CancellationToken ct)
        {
            Received.TrySetResult(message);
            return Task.CompletedTask;
        }
    }
}
