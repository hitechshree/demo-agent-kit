using Quartz;

namespace DemoAgent.Meetings.EntryPoints.Calendar;

/// <summary>Runs <see cref="CalendarPoller"/> on its interval (one at a time).</summary>
[DisallowConcurrentExecution]
public sealed partial class CalendarPollJob(CalendarPoller poller, ILogger<CalendarPollJob> logger) : IJob
{
    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        try
        {
            await poller.RunAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            LogFailed(ex.GetType().Name, (ex as Npgsql.PostgresException)?.SqlState ?? "-");
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Calendar poll failed: {Error} (SQLSTATE {SqlState})")]
    private partial void LogFailed(string error, string sqlState);
}
