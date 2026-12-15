using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace DemoAgent.Shared.Messaging;

/// <summary>
/// Consumes one existing queue (declared by definitions.json) and hands each message to
/// <see cref="IMessageHandler{T}"/> in a fresh DI scope; handlers must be idempotent (a message is redelivered when the
/// channel closes before its ack). A failing handler is retried in process with backoff (transient database or Redis
/// errors); after the last attempt, and for a message that is not valid JSON for <typeparamref name="T"/>, the message
/// is rejected without requeue, which the queue's dead-letter exchange parks in <c>dead.letters</c> (definitions.json),
/// so one poison message cannot block the queue and none is lost silently.
/// </summary>
public sealed partial class RabbitMqConsumer<T>(string queue, RabbitMqConnection connection, IServiceScopeFactory scopes,
    ILogger<RabbitMqConsumer<T>> logger, ushort prefetch = 20) : BackgroundService
{
    // prefetch: unacked messages per consumer (default 20). Long-running handlers (ingestion) pass 1 so queued
    // messages do not hit the broker's consumer timeout while they wait.
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);
    private readonly MessageDispatcher<T> _dispatcher = new(queue, scopes, logger, MessageDispatcher<T>.Backoff);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ConsumeAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogConsumerFailed(queue, ex.GetType().Name);
                await Task.Delay(RetryDelay, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    private async Task ConsumeAsync(CancellationToken ct)
    {
        var conn = await connection.GetAsync(ct).ConfigureAwait(false);
        await using var channel = await conn.CreateChannelAsync(cancellationToken: ct).ConfigureAwait(false);
        await channel.BasicQosAsync(0, prefetch, false, ct).ConfigureAwait(false);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.ChannelShutdownAsync += (_, _) =>
        {
            closed.TrySetResult();
            return Task.CompletedTask;
        };
        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += (_, delivery) => OnReceivedAsync(channel, delivery, ct);
        consumer.ShutdownAsync += (_, _) =>
        {
            closed.TrySetResult();
            return Task.CompletedTask;
        };
        await channel.BasicConsumeAsync(queue, autoAck: false, consumer, ct).ConfigureAwait(false);
        if (channel.IsClosed)
        {
            closed.TrySetResult();
        }

        LogConsuming(queue);
        await closed.Task.WaitAsync(ct).ConfigureAwait(false);
        throw new InvalidOperationException("The consumer channel closed.");
    }

    private async Task OnReceivedAsync(IChannel channel, BasicDeliverEventArgs delivery, CancellationToken ct)
    {
        var handled = await _dispatcher.DispatchAsync(delivery.Body, ct).ConfigureAwait(false);
        await SettleAsync(channel, delivery.DeliveryTag, handled).ConfigureAwait(false);
    }

    /// <summary>Ack, or reject to the dead-letter exchange. A closed channel is not an error here: the message is redelivered.</summary>
    private async Task SettleAsync(IChannel channel, ulong deliveryTag, bool ack)
    {
        try
        {
            if (ack)
            {
                await channel.BasicAckAsync(deliveryTag, false, CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                await channel.BasicNackAsync(deliveryTag, false, requeue: false, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is RabbitMQ.Client.Exceptions.AlreadyClosedException
            or RabbitMQ.Client.Exceptions.OperationInterruptedException or ObjectDisposedException)
        {
            LogSettleFailed(queue, ex.GetType().Name);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Consuming {Queue}")]
    private partial void LogConsuming(string queue);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Consumer of {Queue} failed ({Error}); reconnecting")]
    private partial void LogConsumerFailed(string queue, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not settle a message on {Queue} ({Error}); it will be redelivered")]
    private partial void LogSettleFailed(string queue, string error);
}
