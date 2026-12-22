using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DemoAgent.Shared.Messaging;

/// <summary>
/// Turns one delivered body into a handler call: invalid JSON is rejected, a failing handler is retried in process with
/// <see cref="Backoff"/> (transient database or Redis errors), then rejected. Each attempt runs in a fresh DI scope.
/// The caller acks on true and rejects (dead-letters) on false. Kept apart from the broker so it can be tested.
/// </summary>
public sealed partial class MessageDispatcher<T>(string queue, IServiceScopeFactory scopes, ILogger logger, IReadOnlyList<TimeSpan> backoff)
{
    public static readonly IReadOnlyList<TimeSpan> Backoff =
        [TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3)];

    /// <summary>True when the message was handled; false when it should be dead-lettered.</summary>
    public async Task<bool> DispatchAsync(ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        T? message;
        try
        {
            message = MessageJson.Deserialize<T>(body.Span);
        }
        catch (JsonException)
        {
            message = default;
        }

        if (message is null)
        {
            LogInvalid(queue);
            return false;
        }

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IMessageHandler<T>>().HandleAsync(message, ct).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var last = attempt >= backoff.Count;
                LogHandlerFailed(queue, ex.GetType().Name, attempt + 1, last);
                if (last)
                {
                    return false;
                }

                await Task.Delay(backoff[attempt], ct).ConfigureAwait(false);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rejected a message on {Queue} that is not a valid contract message")]
    private partial void LogInvalid(string queue);

    [LoggerMessage(Level = LogLevel.Error, Message = "Handler for {Queue} failed ({Error}), attempt {Attempt}; dead-lettered: {Parked}")]
    private partial void LogHandlerFailed(string queue, string error, int attempt, bool parked);
}
