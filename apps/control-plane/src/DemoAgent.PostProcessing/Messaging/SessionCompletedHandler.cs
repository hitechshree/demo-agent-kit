using DemoAgent.PostProcessing.Briefs;
using DemoAgent.PostProcessing.Delivery;
using DemoAgent.PostProcessing.Sessions;
using DemoAgent.PostProcessing.Metering;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Messaging;
using Microsoft.Extensions.Options;

namespace DemoAgent.PostProcessing.Messaging;

/// <summary>
/// SessionCompleted (own queue <c>session.completed.postprocessing</c>, ADR 0019): waits <c>BRIEF_SETTLE_SECONDS</c> for
/// the last event batch, reads the session under the message's tenant (RLS; a session of another tenant is not found
/// and the message is dropped), builds and stores the brief, delivers it by email and Slack, and publishes
/// BriefReady. It also meters the session into core.usage_monthly and sends due usage alerts (ADR 0027).
/// Idempotent: when the session already has a brief, only BriefReady is published again (Integrations de-duplicates on
/// <c>brief_id</c>) and nothing is re-sent; metering is once per session (<c>sessions.metered_at</c>).
/// </summary>
public sealed partial class SessionCompletedHandler(ISessionDataStore store, BriefService briefs, BriefDelivery delivery,
    UsageMeter usage, IMessagePublisher publisher, PostProcessingMetrics metrics, IOptions<PostProcessingOptions> options, TimeProvider clock,
    ILogger<SessionCompletedHandler> logger) : IMessageHandler<SessionCompleted>
{
    public const string Exchange = "demo.sessions";
    public const string BriefReadyKey = "brief.ready";

    public Task HandleAsync(SessionCompleted message, CancellationToken ct) => ProcessAsync(message, settle: true, ct);

    /// <summary>
    /// The brief pipeline for one completion. <paramref name="settle"/> = false when the caller already waited
    /// (<see cref="MeetingEndedHandler"/>, which synthesises the completion of a meeting no worker ever ran).
    /// </summary>
    public async Task ProcessAsync(SessionCompleted message, bool settle, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.TenantId == Guid.Empty || message.SessionId == Guid.Empty)
        {
            LogIgnored(message.SessionId, "missing ids");
            return;
        }

        var existing = await store.FindBriefAsync(message.TenantId, message.SessionId, ct).ConfigureAwait(false);
        if (existing is not null)
        {
            await usage.MeterAsync(message.TenantId, message.SessionId, ct).ConfigureAwait(false);
            var targets = await store.DeliveryTargetsAsync(message.TenantId, ct).ConfigureAwait(false);
            await PublishAsync(message, existing.BriefId, existing.LeadScore, null, targets, ct).ConfigureAwait(false);
            LogRepublished(message.SessionId);
            return;
        }

        if (settle && options.Value.SettleSeconds > 0)
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(options.Value.SettleSeconds, 60)), clock, ct).ConfigureAwait(false);
        }

        // After the settle wait the Orchestrator has normally recorded the end (duration, cost) that metering reads.
        await usage.MeterAsync(message.TenantId, message.SessionId, ct).ConfigureAwait(false);
        var session = await store.LoadAsync(message.TenantId, message.SessionId, ct).ConfigureAwait(false);
        if (session is null)
        {
            LogIgnored(message.SessionId, "no such session for this tenant");
            return;
        }

        var result = await briefs.BuildAsync(message, session, ct).ConfigureAwait(false);
        if (!await store.InsertBriefAsync(message.TenantId, result.Stored, ct).ConfigureAwait(false))
        {
            LogIgnored(message.SessionId, "brief stored concurrently");
            return;
        }

        var deliveryTargets = await store.DeliveryTargetsAsync(message.TenantId, ct).ConfigureAwait(false);
        var outcome = await delivery.DeliverAsync(result.Brief, session.AppName, deliveryTargets, ct).ConfigureAwait(false);
        await PublishAsync(message, result.Stored.BriefId, result.Stored.LeadScore, session.Visitor?.Id, deliveryTargets, ct)
            .ConfigureAwait(false);
        var source = result.Draft.FromModel ? "model" : "fallback";
        metrics.BriefStored(source, result.Draft.Attempts, clock.GetUtcNow() - message.EndedAt);
        var score = BriefAssembler.Wire(result.Stored.LeadScore);
        LogStored(message.SessionId, score, source, outcome.EmailsSent, outcome.SlackSent);
    }

    private async Task PublishAsync(SessionCompleted message, Guid briefId, LeadScore score, Guid? visitorId, DeliveryTargets targets,
        CancellationToken ct)
    {
        var ready = new BriefReady(briefId, message.SessionId, targets.CrmTargets, score, Guid.CreateVersion7(), 1, clock.GetUtcNow(),
            message.SessionId, message.TenantId, visitorId);
        await publisher.PublishAsync(Exchange, BriefReadyKey, ready, mandatory: false, expiration: null, ct).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Brief for session {SessionId} stored: {LeadScore} ({Source}); emails {Emails}, slack {Slack}")]
    private partial void LogStored(Guid sessionId, string leadScore, string source, int emails, int slack);

    [LoggerMessage(Level = LogLevel.Information, Message = "Session {SessionId} already has a brief; BriefReady published again")]
    private partial void LogRepublished(Guid sessionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ignored SessionCompleted for {SessionId}: {Reason}")]
    private partial void LogIgnored(Guid sessionId, string reason);
}
