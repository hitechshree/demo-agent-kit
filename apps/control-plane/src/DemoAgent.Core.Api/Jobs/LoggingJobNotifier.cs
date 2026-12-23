namespace DemoAgent.Core.Api.Jobs;

/// <summary>The default <see cref="IJobNotifier"/>: one structured log line per notice and per alert (ADR 0043).</summary>
public sealed partial class LoggingJobNotifier(ILogger<LoggingJobNotifier> logger) : IJobNotifier
{
    public Task NotifyAsync(JobNotice notice, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(notice);
        LogNotice(logger, notice.JobId, notice.Kind, notice.AppId, notice.TenantId, notice.Status, notice.Alerts.Count);
        foreach (var alert in notice.Alerts)
        {
            LogAlert(logger, notice.JobId, alert.Kind, alert.PlaybookKey);
        }

        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Job {JobId} ({Kind}) of app {AppId}, tenant {TenantId}: {Status} with {Alerts} alert(s).")]
    private static partial void LogNotice(ILogger logger, Guid jobId, string kind, Guid appId, Guid tenantId, string status, int alerts);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId} alert {Kind} (playbook {PlaybookKey}).")]
    private static partial void LogAlert(ILogger logger, Guid jobId, string kind, string? playbookKey);
}
