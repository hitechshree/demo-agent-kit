using DemoAgent.Shared.Email;
using DemoAgent.PostProcessing.Sessions;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Secrets;

namespace DemoAgent.PostProcessing.Delivery;

/// <summary>
/// Sends a brief to the tenant's email recipients (one message, all recipients) and Slack webhooks. Each channel is
/// best effort: a failure is logged without addresses or URLs and counted, and never stops the others or the
/// BriefReady message. Slack webhook URLs are read from the secret store (<c>integrations.secret_ref</c>, key
/// <c>webhook_url</c>) and never logged.
/// </summary>
public sealed partial class BriefDelivery(IEmailSender email, ISlackNotifier slack, ISecretStore secrets, PostProcessingMetrics metrics,
    ILogger<BriefDelivery> logger)
{
    public const string WebhookUrlKey = "webhook_url";

    public async Task<DeliveryOutcome> DeliverAsync(Brief brief, string appName, DeliveryTargets targets, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(brief);
        ArgumentNullException.ThrowIfNull(targets);
        var (emailsSent, emailsFailed) = await EmailAsync(brief, appName, targets.EmailRecipients, ct).ConfigureAwait(false);
        var slackSent = 0;
        var slackFailed = 0;
        foreach (var secretRef in targets.SlackSecretRefs)
        {
            if (await SlackAsync(brief, appName, secretRef, ct).ConfigureAwait(false))
            {
                slackSent++;
            }
            else
            {
                slackFailed++;
            }
        }

        return new DeliveryOutcome(emailsSent, emailsFailed, slackSent, slackFailed);
    }

    private async Task<(int Sent, int Failed)> EmailAsync(Brief brief, string appName, IReadOnlyList<string> to, CancellationToken ct)
    {
        if (to.Count == 0)
        {
            return (0, 0);
        }

        if (!email.Enabled)
        {
            LogEmailDisabled(brief.SessionId, to.Count);
            return (0, 0);
        }

        try
        {
            await email.SendAsync(BriefRenderer.Email(brief, appName, to), ct).ConfigureAwait(false);
            metrics.Delivered("email", ok: true);
            return (1, 0);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            metrics.Delivered("email", ok: false);
            LogFailed(brief.SessionId, "email", ex.GetType().Name);
            return (0, 1);
        }
    }

    private async Task<bool> SlackAsync(Brief brief, string appName, string secretRef, CancellationToken ct)
    {
        try
        {
            var secret = await secrets.GetAsync(secretRef, ct).ConfigureAwait(false);
            if (secret is null || !secret.TryGetValue(WebhookUrlKey, out var url) || string.IsNullOrWhiteSpace(url))
            {
                metrics.Delivered("slack", ok: false);
                LogFailed(brief.SessionId, "slack", "no webhook_url in the secret");
                return false;
            }

            await slack.PostAsync(url, BriefRenderer.Slack(brief, appName), ct).ConfigureAwait(false);
            metrics.Delivered("slack", ok: true);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            metrics.Delivered("slack", ok: false);
            LogFailed(brief.SessionId, "slack", ex.GetType().Name);
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Brief {SessionId}: {Count} email recipients configured but SMTP_URL is empty")]
    private partial void LogEmailDisabled(Guid sessionId, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Brief {SessionId}: {Channel} delivery failed ({Error})")]
    private partial void LogFailed(Guid sessionId, string channel, string error);
}
