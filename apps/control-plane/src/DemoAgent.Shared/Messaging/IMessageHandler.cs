namespace DemoAgent.Shared.Messaging;

/// <summary>Handles one message type from a queue. Handlers must be idempotent: delivery is at least once.</summary>
public interface IMessageHandler<in T>
{
    Task HandleAsync(T message, CancellationToken ct);
}
