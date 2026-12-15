namespace DemoAgent.Core.Api.Data;

/// <summary>Runs <see cref="SessionEventPartitions"/> at start-up and then daily. Failures are logged and retried.</summary>
internal sealed partial class PartitionMaintenanceService(
    SessionEventPartitions partitions, ILogger<PartitionMaintenanceService> logger, TimeSpan retryAfterFailure)
    : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(24);
    private static readonly TimeSpan DefaultRetryAfterFailure = TimeSpan.FromMinutes(15);

    public PartitionMaintenanceService(SessionEventPartitions partitions, ILogger<PartitionMaintenanceService> logger)
        : this(partitions, logger, DefaultRetryAfterFailure)
    {
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var wait = Interval;
            try
            {
                var created = await partitions.EnsureAsync(stoppingToken).ConfigureAwait(false);
                LogEnsured(created);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // Type and SQLSTATE only: driver messages can name the host, port or user (hard rule 12).
                LogFailed(ex.GetType().Name, (ex as Npgsql.PostgresException)?.SqlState ?? "-");
                wait = retryAfterFailure;
            }

            try
            {
                await Task.Delay(wait, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "session_events partitions ensured; created {Created}")]
    private partial void LogEnsured(int created);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "session_events partition maintenance failed: {Error} (SQLSTATE {SqlState}); retrying")]
    private partial void LogFailed(string error, string sqlState);
}
