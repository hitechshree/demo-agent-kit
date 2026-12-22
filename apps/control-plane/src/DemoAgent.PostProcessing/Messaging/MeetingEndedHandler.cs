using DemoAgent.PostProcessing.Meetings;
using DemoAgent.PostProcessing.Sessions;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Messaging;
using Microsoft.Extensions.Options;

namespace DemoAgent.PostProcessing.Messaging;

/// <summary>
/// MeetingBotStateChanged (own queue <c>meeting.state.postprocessing</c>, ADR 0035). A meeting bot that ends before a
/// worker took its session (waiting-room timeout, removed from the lobby, provider failure, ended before admission)
/// never produces a SessionCompleted, so sales would get no brief. When a bot reaches <c>left</c> or <c>failed</c>, this
/// handler waits <c>BRIEF_SETTLE_SECONDS</c>, reads the session under the message's tenant (RLS) and, only when the
/// session is <c>failed</c> without a worker, runs the normal brief pipeline with a synthesised completion. Sessions a
/// worker ran get their brief from the worker's SessionCompleted; cancelled scheduled bots get none. Idempotent through
/// the pipeline (one brief per session).
/// </summary>
public sealed partial class MeetingEndedHandler(ISessionDataStore store, SessionCompletedHandler pipeline,
    IOptions<PostProcessingOptions> options, TimeProvider clock, ILogger<MeetingEndedHandler> logger)
    : IMessageHandler<MeetingBotStateChanged>
{
    public async Task HandleAsync(MeetingBotStateChanged message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.To is not (MeetingBotState.Left or MeetingBotState.Failed))
        {
            return;
        }

        if (message.TenantId is not { } tenantId || tenantId == Guid.Empty || message.SessionId is not { } sessionId
            || sessionId == Guid.Empty)
        {
            LogIgnored(message.MeetingBotId, "missing tenant or session id");
            return;
        }

        if (message.Detail == MeetingOutcomes.CancelledReason)
        {
            LogIgnored(message.MeetingBotId, "bot cancelled before joining");
            return;
        }

        if (options.Value.SettleSeconds > 0)
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(options.Value.SettleSeconds, 60)), clock, ct).ConfigureAwait(false);
        }

        var session = await store.LoadAsync(tenantId, sessionId, ct).ConfigureAwait(false);
        if (session is null || !session.IsMeeting)
        {
            LogIgnored(message.MeetingBotId, "no such meeting session for this tenant");
            return;
        }

        if (session.WorkerAssigned || session.Status != "failed")
        {
            // A worker ran (or still runs) the session: its SessionCompleted brings the brief.
            return;
        }

        if (session.Meeting?.LeaveReason == MeetingOutcomes.CancelledReason)
        {
            LogIgnored(message.MeetingBotId, "bot cancelled before joining");
            return;
        }

        var outcome = MeetingOutcomes.Classify(session.Meeting ?? MeetingFacts.None, null);
        var endedAt = session.Meeting?.LeftAt ?? message.At;
        var completed = new SessionCompleted(null, sessionId, 0, MeetingOutcomes.EndReasonFor(outcome), endedAt, Guid.CreateVersion7(),
            null, null, null, 1, clock.GetUtcNow(), sessionId, tenantId, null, new Usage(session.DurationSeconds ?? 0, 0, 0, 0, 0, 0, 0, 0));
        LogNoWorker(message.MeetingBotId, outcome);
        await pipeline.ProcessAsync(completed, settle: false, ct).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Meeting bot {MeetingBotId} ended ({Outcome}) before a worker ran its session; writing the brief")]
    private partial void LogNoWorker(Guid meetingBotId, string outcome);

    [LoggerMessage(Level = LogLevel.Information, Message = "Ignored MeetingBotStateChanged for bot {MeetingBotId}: {Reason}")]
    private partial void LogIgnored(Guid meetingBotId, string reason);
}
