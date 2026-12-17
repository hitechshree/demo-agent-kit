using Quartz;

namespace DemoAgent.Meetings.Scheduling;

/// <summary>Runs <see cref="MeetingSweep"/> every 30 s (one at a time).</summary>
[DisallowConcurrentExecution]
public sealed partial class MeetingSweepJob(MeetingSweep sweep, ILogger<MeetingSweepJob> logger) : IJob
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        try
        {
            await sweep.RunAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Type and SQLSTATE only: driver messages can name the host or user (hard rule 12).
            LogFailed(ex.GetType().Name, (ex as Npgsql.PostgresException)?.SqlState ?? "-");
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Meeting sweep failed: {Error} (SQLSTATE {SqlState})")]
    private partial void LogFailed(string error, string sqlState);
}
