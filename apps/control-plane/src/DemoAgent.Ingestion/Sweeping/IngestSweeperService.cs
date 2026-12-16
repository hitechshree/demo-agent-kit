namespace DemoAgent.Ingestion.Sweeping;

/// <summary>
/// Runs <see cref="IngestSweeper"/> once at start and then every <see cref="IngestSweepOptions.Interval"/> (ADR 0040).
/// Several replicas may sweep at once: every change is conditional on the row still being stuck, so a source is reset
/// (and re-enqueued) by one of them only.
/// </summary>
internal sealed partial class IngestSweeperService(IngestSweeper sweeper, IngestSweepOptions options, TimeProvider clock,
    ILogger<IngestSweeperService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Interval, clock);
        do
        {
            await SweepOnceAsync(stoppingToken).ConfigureAwait(false);
        }
        while (await NextAsync(timer, stoppingToken).ConfigureAwait(false));
    }

    internal async Task SweepOnceAsync(CancellationToken ct)
    {
        try
        {
            await sweeper.RunAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A database outage must not stop the service; the next tick tries again.
            LogFailed(ex.GetType().Name, ex);
        }
    }

    private static async Task<bool> NextAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            return await timer.WaitForNextTickAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Ingestion sweep failed: {Error}")]
    private partial void LogFailed(string error, Exception exception);
}
