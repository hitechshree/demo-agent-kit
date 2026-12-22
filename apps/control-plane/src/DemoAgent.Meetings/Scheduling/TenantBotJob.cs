using DemoAgent.Shared.Tenancy;
using Quartz;

namespace DemoAgent.Meetings.Scheduling;

/// <summary>
/// Base of the per-bot jobs: Quartz runs each in its own DI scope; the scope's tenant is set from the job data before
/// the service touches the database. Failures are logged (ids and type only) and not retried: the sweep retries.
/// </summary>
public abstract partial class TenantBotJob(TenantContext tenant, MeetingBotService service, ILogger logger) : IJob
{
    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var data = context.MergedJobDataMap;
        if (!Guid.TryParse(data.GetString(QuartzMeetingScheduler.TenantKey), out var tenantId)
            || !Guid.TryParse(data.GetString(QuartzMeetingScheduler.BotKey), out var botId))
        {
            return;
        }

        tenant.Set(tenantId);
        try
        {
            await RunAsync(service, botId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            LogFailed(GetType().Name, botId, ex.GetType().Name);
        }
    }

    protected abstract Task RunAsync(MeetingBotService service, Guid meetingBotId, CancellationToken ct);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Job} for meeting bot {MeetingBotId} failed: {Error}")]
    private partial void LogFailed(string job, Guid meetingBotId, string error);
}
