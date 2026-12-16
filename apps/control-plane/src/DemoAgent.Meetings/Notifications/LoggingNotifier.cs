namespace DemoAgent.Meetings.Notifications;

/// <summary>Default notifier until the email/Slack senders exist: logs the notice (ids only).</summary>
public sealed partial class LoggingNotifier(ILogger<LoggingNotifier> logger) : INotifier
{
    public Task NotifyAsync(MeetingNotice notice, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(notice);
        LogNotice(notice.Kind, notice.MeetingBotId, notice.TenantId, notice.RequestedBy);
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Meeting notice {Kind} for bot {MeetingBotId} (tenant {TenantId}, requester {RequestedBy})")]
    private partial void LogNotice(string kind, Guid meetingBotId, Guid tenantId, Guid? requestedBy);
}
