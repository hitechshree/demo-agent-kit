namespace DemoAgent.Meetings.Scheduling;

/// <summary>
/// One-shot jobs for a bot: the join at <c>join_at - 60 s</c> and the waiting-room check. The periodic sweep
/// (<see cref="MeetingSweepJob"/>) catches anything a restart lost, so these are for timing, not durability.
/// </summary>
public interface IMeetingScheduler
{
    /// <summary>How long before <c>join_at</c> the bot is sent (task 2.1).</summary>
    public static readonly TimeSpan JoinLead = TimeSpan.FromSeconds(60);

    Task ScheduleJoinAsync(Guid tenantId, Guid meetingBotId, DateTimeOffset at, CancellationToken ct);

    Task ScheduleWaitingRoomCheckAsync(Guid tenantId, Guid meetingBotId, DateTimeOffset at, CancellationToken ct);
}
