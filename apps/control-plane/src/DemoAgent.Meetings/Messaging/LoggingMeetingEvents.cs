using DemoAgent.Shared.Contracts;

namespace DemoAgent.Meetings.Messaging;

/// <summary>Local/dev/test without RABBITMQ_URL: messages are logged (ids and states only), not delivered.</summary>
public sealed partial class LoggingMeetingEvents(ILogger<LoggingMeetingEvents> logger) : IMeetingEvents
{
    public Task PublishStateAsync(MeetingBotStateChanged change, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);
        LogState(change.MeetingBotId, change.From, change.To);
        return Task.CompletedTask;
    }

    public Task SendCommandAsync(Guid sessionId, MeetingCommand command, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);
        LogCommand(command.Command, sessionId);
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "No broker: meeting bot {MeetingBotId} {From} -> {To} not published")]
    private partial void LogState(Guid meetingBotId, MeetingBotState from, MeetingBotState to);

    [LoggerMessage(Level = LogLevel.Warning, Message = "No broker: meeting command {Command} for session {SessionId} not delivered")]
    private partial void LogCommand(MeetingCommandCommand command, Guid sessionId);
}
