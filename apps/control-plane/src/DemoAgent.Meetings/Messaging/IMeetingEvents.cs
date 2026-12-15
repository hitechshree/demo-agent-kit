using DemoAgent.Shared.Contracts;

namespace DemoAgent.Meetings.Messaging;

/// <summary>Meeting messages of 01-contracts.md section 3.6 on the <c>demo.sessions</c> exchange.</summary>
public interface IMeetingEvents
{
    /// <summary><c>MeetingBotStateChanged</c> [<c>meeting.state</c>].</summary>
    Task PublishStateAsync(MeetingBotStateChanged change, CancellationToken ct);

    /// <summary><c>MeetingCommand</c> [<c>meeting.command.&lt;session_id&gt;</c>] to the session's worker.</summary>
    Task SendCommandAsync(Guid sessionId, MeetingCommand command, CancellationToken ct);
}
