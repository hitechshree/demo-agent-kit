using Quartz;

namespace DemoAgent.Meetings.Scheduling;

/// <summary>
/// Quartz.NET one-shot triggers (in-memory store; ADR 0024). The job data carries the tenant read from the bot row,
/// which was written under the requester's JWT tenant, so jobs act for that tenant only.
/// </summary>
public sealed class QuartzMeetingScheduler(ISchedulerFactory schedulers) : IMeetingScheduler
{
    public const string TenantKey = "tenant_id";
    public const string BotKey = "meeting_bot_id";

    public Task ScheduleJoinAsync(Guid tenantId, Guid meetingBotId, DateTimeOffset at, CancellationToken ct) =>
        ScheduleAsync<JoinMeetingJob>("join", tenantId, meetingBotId, at, ct);

    public Task ScheduleWaitingRoomCheckAsync(Guid tenantId, Guid meetingBotId, DateTimeOffset at, CancellationToken ct) =>
        ScheduleAsync<WaitingRoomTimeoutJob>("waiting-room", tenantId, meetingBotId, at, ct);

    private async Task ScheduleAsync<TJob>(string kind, Guid tenantId, Guid meetingBotId, DateTimeOffset at, CancellationToken ct)
        where TJob : IJob
    {
        var scheduler = await schedulers.GetScheduler(ct).ConfigureAwait(false);
        var job = JobBuilder.Create<TJob>()
            .WithIdentity($"{kind}-{meetingBotId}", "meetings")
            .UsingJobData(TenantKey, tenantId.ToString())
            .UsingJobData(BotKey, meetingBotId.ToString())
            .Build();
        var trigger = TriggerBuilder.Create()
            .WithIdentity($"{kind}-{meetingBotId}", "meetings")
            .StartAt(at)
            .WithSimpleSchedule(s => s.WithMisfireInstruction(SimpleTriggerMisfireInstruction.FireNow))
            .Build();
        await scheduler.ScheduleJob(job, [trigger], new ScheduleJobOptions { Replace = true }, ct).ConfigureAwait(false);
    }
}
