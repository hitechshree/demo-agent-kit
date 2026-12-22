using DemoAgent.PostProcessing.Delivery;
using DemoAgent.Shared.Email;
using DemoAgent.Shared.Metering;
using Microsoft.Extensions.Options;

namespace DemoAgent.PostProcessing.Metering;

/// <summary>
/// Meters a completed session into core.usage_monthly and sends the 80 % and 100 % alerts by email, each at most once
/// per tenant and month: the alert is claimed in the database (<c>alert_80_sent_at</c> / <c>alert_100_sent_at</c>)
/// before it is sent, and the claim is cleared again when sending fails, so the next metered session of the month tries
/// again. A failed alert never fails the message: the brief must not depend on the mail server (ADR 0027).
/// </summary>
public sealed partial class UsageMeter(IUsageStore store, IEmailSender email, PlanAllowances plans, PostProcessingMetrics metrics,
    IOptions<PostProcessingOptions> options, TimeProvider clock, ILogger<UsageMeter> logger)
{
    /// <summary>Meters the session and sends due alerts. Throws only on database errors (the message is then retried).</summary>
    public async Task<MeterResult> MeterAsync(Guid tenantId, Guid sessionId, CancellationToken ct)
    {
        var result = await store.MeterAsync(tenantId, sessionId, ct).ConfigureAwait(false);
        if (result.Outcome is MeterOutcome.NotFound or MeterOutcome.NotEnded || result.Usage is not { } usage)
        {
            metrics.UsageMetered(result.Outcome, 0);
            LogNotMetered(sessionId, result.Outcome);
            return result;
        }

        metrics.UsageMetered(result.Outcome, result.Outcome == MeterOutcome.Metered ? result.BilledMinutes : 0);
        if (result.Outcome == MeterOutcome.Metered)
        {
            LogMetered(sessionId, result.BilledMinutes, usage.Month);
        }

        // Alerts are about the running month; a late message for a past month only updates the totals.
        if (usage.Month == UsageMath.MonthOf(clock.GetUtcNow()))
        {
            await AlertAsync(tenantId, usage, ct).ConfigureAwait(false);
        }

        return result;
    }

    private async Task AlertAsync(Guid tenantId, UsageMonth usage, CancellationToken ct)
    {
        var allowance = plans.For(usage.Plan, usage.AllowanceOverride);
        var level = UsageMath.Level(usage.Minutes, allowance);
        if (level == UsageAlertLevel.None)
        {
            return;
        }

        var claimedWarning = usage.Alert80SentAt is null
            && await store.ClaimAlertAsync(tenantId, usage.Month, UsageAlertLevel.Warning, ct).ConfigureAwait(false);
        var claimedReached = level == UsageAlertLevel.Reached && usage.Alert100SentAt is null
            && await store.ClaimAlertAsync(tenantId, usage.Month, UsageAlertLevel.Reached, ct).ConfigureAwait(false);
        if (!claimedWarning && !claimedReached)
        {
            return;
        }

        // Crossing 80 % and 100 % with one session sends only the 100 % email.
        var send = claimedReached ? UsageAlertLevel.Reached : UsageAlertLevel.Warning;
        try
        {
            await SendAsync(tenantId, send, usage, allowance, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            metrics.UsageAlert(send, "failed");
            LogAlertFailed(tenantId, (int)send, ex.GetType().Name);
            await ReleaseAsync(tenantId, usage.Month, claimedWarning, claimedReached).ConfigureAwait(false);
        }
    }

    private async Task SendAsync(Guid tenantId, UsageAlertLevel level, UsageMonth usage, int allowance, CancellationToken ct)
    {
        if (!email.Enabled)
        {
            // The console banner still shows the state; there is no channel to retry on.
            metrics.UsageAlert(level, "email_disabled");
            LogEmailDisabled(tenantId, (int)level);
            return;
        }

        var to = await store.AlertRecipientsAsync(tenantId, ct).ConfigureAwait(false);
        if (to.Count == 0)
        {
            metrics.UsageAlert(level, "no_recipients");
            LogNoRecipients(tenantId, (int)level);
            return;
        }

        await email.SendAsync(UsageAlertEmail.Render(level, usage, allowance, options.Value.AdminConsoleUrl, to), ct).ConfigureAwait(false);
        metrics.UsageAlert(level, "sent");
        LogAlertSent(tenantId, (int)level, to.Count);
    }

    private async Task ReleaseAsync(Guid tenantId, DateOnly month, bool warning, bool reached)
    {
        if (reached)
        {
            await store.ReleaseAlertAsync(tenantId, month, UsageAlertLevel.Reached, CancellationToken.None).ConfigureAwait(false);
        }

        if (warning)
        {
            await store.ReleaseAlertAsync(tenantId, month, UsageAlertLevel.Warning, CancellationToken.None).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Session {SessionId} metered: {Minutes} min in {Month}")]
    private partial void LogMetered(Guid sessionId, int minutes, DateOnly month);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Session {SessionId} not metered: {Outcome}")]
    private partial void LogNotMetered(Guid sessionId, MeterOutcome outcome);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Usage alert {Percent}% sent for tenant {TenantId} to {Count} recipient(s)")]
    private partial void LogAlertSent(Guid tenantId, int percent, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Usage alert {Percent}% for tenant {TenantId} not sent: {Error}")]
    private partial void LogAlertFailed(Guid tenantId, int percent, string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "Usage alert {Percent}% for tenant {TenantId}: email is not configured")]
    private partial void LogEmailDisabled(Guid tenantId, int percent);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Usage alert {Percent}% for tenant {TenantId}: no owner or admin to email")]
    private partial void LogNoRecipients(Guid tenantId, int percent);
}
