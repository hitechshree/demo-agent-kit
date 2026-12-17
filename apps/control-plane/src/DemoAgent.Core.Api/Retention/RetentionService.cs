namespace DemoAgent.Core.Api.Retention;

/// <summary>Runs <see cref="RetentionJob"/> every <see cref="RetentionOptions.Interval"/>; failures are logged and retried.</summary>
internal sealed partial class RetentionService(
    IServiceProvider services, RetentionOptions options, ILogger<RetentionService> logger, TimeSpan retryAfterFailure)
    : BackgroundService
{
    private static readonly TimeSpan DefaultRetryAfterFailure = TimeSpan.FromMinutes(30);

    public RetentionService(IServiceProvider services, RetentionOptions options, ILogger<RetentionService> logger)
        : this(services, options, logger, DefaultRetryAfterFailure)
    {
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var wait = options.Interval;
            try
            {
                await services.GetRequiredService<RetentionJob>().RunAsync(stoppingToken).ConfigureAwait(false);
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

    [LoggerMessage(Level = LogLevel.Error, Message = "Retention run failed: {Error} (SQLSTATE {SqlState}); retrying")]
    private partial void LogFailed(string error, string sqlState);
}
