using DemoAgent.Shared.Tenancy;

namespace DemoAgent.Meetings.Scheduling;

/// <summary>Sends a scheduled bot at <c>join_at - 60 s</c>.</summary>
public sealed class JoinMeetingJob(TenantContext tenant, MeetingBotService service, ILogger<JoinMeetingJob> logger)
    : TenantBotJob(tenant, service, logger)
{
    protected override Task RunAsync(MeetingBotService service, Guid meetingBotId, CancellationToken ct) =>
        service.JoinAsync(meetingBotId, ct);
}
