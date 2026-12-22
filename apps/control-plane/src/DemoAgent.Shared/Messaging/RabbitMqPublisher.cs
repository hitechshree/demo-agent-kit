using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace DemoAgent.Shared.Messaging;

/// <summary>
/// Publishes with publisher confirms and returns tracked by the client: <c>PublishAsync</c> completes when the
/// broker has confirmed, and an unroutable mandatory message surfaces as <see cref="PublishReturnException"/>.
/// One channel, serialized: publishes are small and the confirm round trip dominates.
/// </summary>
public sealed class RabbitMqPublisher(RabbitMqConnection connection) : IMessagePublisher, IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IChannel? _channel;

    public async Task<bool> PublishAsync<T>(string exchange, string routingKey, T message, bool mandatory, TimeSpan? expiration,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(exchange);
        ArgumentException.ThrowIfNullOrEmpty(routingKey);
        var body = MessageJson.Serialize(message);
        var properties = new BasicProperties
        {
            ContentType = "application/json",
            DeliveryMode = DeliveryModes.Persistent,
            Type = typeof(T).Name,
            Expiration = expiration is { } ttl
                ? ((long)ttl.TotalMilliseconds).ToString(System.Globalization.CultureInfo.InvariantCulture)
                : null,
        };
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var channel = await ChannelAsync(ct).ConfigureAwait(false);
            await channel.BasicPublishAsync(exchange, routingKey, mandatory, properties, body, ct).ConfigureAwait(false);
            return true;
        }
        catch (PublishReturnException)
        {
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<IChannel> ChannelAsync(CancellationToken ct)
    {
        if (_channel is { IsOpen: true } open)
        {
            return open;
        }

        if (_channel is not null)
        {
            await _channel.DisposeAsync().ConfigureAwait(false);
        }

        var conn = await connection.GetAsync(ct).ConfigureAwait(false);
        _channel = await conn.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), ct)
            .ConfigureAwait(false);
        return _channel;
    }

    public async ValueTask DisposeAsync()
    {
        if (_channel is not null)
        {
            await _channel.DisposeAsync().ConfigureAwait(false);
        }

        _gate.Dispose();
    }
}
