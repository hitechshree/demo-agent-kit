using Microsoft.Extensions.Logging;
using RabbitMQ.Client;

namespace DemoAgent.Shared.Messaging;

/// <summary>
/// One RabbitMQ connection per process (RABBITMQ_URL), opened on first use. The client's automatic recovery is off:
/// a closed connection is replaced on the next <see cref="GetAsync"/>, and publishers and consumers recreate their
/// channels themselves (one reconnect mechanism, no duplicate consumers after a recovery). Channels are cheap; each
/// publisher or consumer owns its own.
/// </summary>
public sealed partial class RabbitMqConnection(string url, string clientName, ILogger<RabbitMqConnection> logger) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IConnection? _connection;

    public async Task<IConnection> GetAsync(CancellationToken ct)
    {
        if (_connection is { IsOpen: true } open)
        {
            return open;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_connection is { IsOpen: true } again)
            {
                return again;
            }

            var factory = new ConnectionFactory
            {
                Uri = new Uri(url),
                ClientProvidedName = clientName,
                AutomaticRecoveryEnabled = false,
                TopologyRecoveryEnabled = false,
                RequestedConnectionTimeout = TimeSpan.FromSeconds(5),
            };
            if (_connection is not null)
            {
                await _connection.DisposeAsync().ConfigureAwait(false);
            }

            _connection = await factory.CreateConnectionAsync(ct).ConfigureAwait(false);
            LogConnected(clientName);
            return _connection;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null)
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
        }

        _gate.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "RabbitMQ connected as {ClientName}")]
    private partial void LogConnected(string clientName);
}
