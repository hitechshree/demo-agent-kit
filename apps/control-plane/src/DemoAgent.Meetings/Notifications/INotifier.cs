namespace DemoAgent.Meetings.Notifications;

/// <summary>
/// Tells the person who sent the bot what happened (task 2.1: waiting-room timeout -> email/Slack). A small local
/// interface for now; to be unified with the email/Slack senders of DemoAgent.PostProcessing (ADR 0024).
/// </summary>
public interface INotifier
{
    Task NotifyAsync(MeetingNotice notice, CancellationToken ct);
}

/// <summary>A notice about a bot. No meeting URL, no personal data: the sender resolves the requester's address.</summary>
public sealed record MeetingNotice(string Kind, Guid TenantId, Guid MeetingBotId, Guid SessionId, Guid? RequestedBy, string Platform)
{
    public const string WaitingRoomTimeout = "waiting_room_timeout";
}
