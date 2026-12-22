namespace DemoAgent.Shared.Messaging;

/// <summary>
/// Publishes contract messages as plain JSON (the Python worker reads them with aio-pika; ADR 0014). Exchanges and
/// queues are declared by infra/rabbitmq/definitions.json, never by the publisher.
/// </summary>
public interface IMessagePublisher
{
    /// <summary>
    /// Publishes <paramref name="message"/> and waits for the broker's confirm. With <paramref name="mandatory"/> it
    /// returns false when no queue took the message (for example a worker queue that no longer exists).
    /// </summary>
    Task<bool> PublishAsync<T>(string exchange, string routingKey, T message, bool mandatory, TimeSpan? expiration, CancellationToken ct);
}
