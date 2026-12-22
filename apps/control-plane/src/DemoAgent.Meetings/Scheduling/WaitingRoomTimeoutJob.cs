using DemoAgent.Shared.Tenancy;

namespace DemoAgent.Meetings.Scheduling;

/// <summary>Leaves and notifies when a bot is still in the waiting room after WAITING_ROOM_TIMEOUT_MIN.</summary>
public sealed class WaitingRoomTimeoutJob(TenantContext tenant, MeetingBotService service, ILogger<WaitingRoomTimeoutJob> logger)
    : TenantBotJob(tenant, service, logger)
{
    protected override Task RunAsync(MeetingBotService service, Guid meetingBotId, CancellationToken ct) =>
        service.CheckWaitingRoomAsync(meetingBotId, ct);
}
