using DemoAgent.Orchestrator.Pool;
using DemoAgent.Orchestrator.Tokens;
using DemoAgent.Shared.Egress;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Messaging;
using Microsoft.Extensions.Options;

namespace DemoAgent.Orchestrator.Assignment;

/// <summary>
/// AssignWorkerAsync (03-api.md section 4.1, timeout ASSIGN_TIMEOUT_MS): take a ready worker of the session's region,
/// send it <c>AssignSession</c> on its own queue <c>worker.&lt;id&gt;</c> (default exchange, mandatory, confirmed),
/// and return the visitor's LiveKit token. A worker whose queue is gone is skipped; while none is ready the pool is
/// polled until the timeout, then the answer is null (Core.Api answers 503 no_capacity). A worker is never put back in
/// the ready set by the Orchestrator: after an unconfirmed publish it may hold the session, so it is left to re-add
/// itself with its next ready heartbeat (ADR 0014), and a worker never gets two sessions (hard rule 6).
/// Before any worker is taken, the session is granted egress (ADR 0044): a random proxy token goes into
/// <c>AssignSession</c>, its hash and the app's allowlist into Redis; the grant is revoked when no worker got the
/// session and dropped with the assignment when the session ends.
/// </summary>
public sealed partial class AssignmentService(IWorkerPool pool, IMessagePublisher publisher, TokenMinter tokens,
    IEgressAllowlistStore egress, IOptions<OrchestratorOptions> options, OrchestratorMetrics metrics, TimeProvider clock,
    ILogger<AssignmentService> logger)
{
    public const int SchemaVersion = 1;
    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>A publish that has taken a worker gets this long, even past the assign timeout.</summary>
    public static readonly TimeSpan PublishTimeout = TimeSpan.FromSeconds(2);

    /// <summary>An AssignSession nobody consumed by then is stale: the visitor has been told there is no capacity.</summary>
    public static readonly TimeSpan MessageExpiry = TimeSpan.FromSeconds(30);

    public static string QueueFor(string workerId) => "worker." + workerId;

    public async Task<AssignResult?> AssignAsync(AssignRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var started = clock.GetTimestamp();
        string? proxyToken;
        try
        {
            proxyToken = await GrantEgressAsync(request, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is StackExchange.Redis.RedisException or TimeoutException)
        {
            // Without the grant the browser could not reach the target app: fail now, not at login.
            LogGrantFailed(request.SessionId, ex.GetType().Name);
            metrics.RecordAssignWait(clock.GetElapsedTime(started), "failed");
            return null;
        }

        AssignResult? result;
        try
        {
            result = await AssignWorkerAsync(request, proxyToken, started, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (proxyToken is not null)
        {
            await RevokeQuietlyAsync(request.SessionId).ConfigureAwait(false);
            throw;
        }

        if (result is null && proxyToken is not null)
        {
            await RevokeQuietlyAsync(request.SessionId).ConfigureAwait(false);
        }

        return result;
    }

    private async Task<string?> GrantEgressAsync(AssignRequest request, CancellationToken ct)
    {
        if (request.UrlAllowlist is not { Count: > 0 } allowlist)
        {
            return null;
        }

        var token = EgressKeys.NewProxyToken();
        await egress.GrantSessionAsync(request.SessionId, request.AppId, allowlist, token, request.MaxMinutes, ct).ConfigureAwait(false);
        return token;
    }

    private async Task RevokeQuietlyAsync(Guid sessionId)
    {
        try
        {
            await egress.RevokeSessionAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is StackExchange.Redis.RedisException or TimeoutException)
        {
            LogRevokeFailed(sessionId, ex.GetType().Name); // the grant's TTL removes it
        }
    }

    private async Task<AssignResult?> AssignWorkerAsync(AssignRequest request, string? proxyToken, long started, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(options.Value.AssignTimeoutMs));
        try
        {
            while (true)
            {
                var workerId = await pool.TakeReadyAsync(request.Region, timeout.Token).ConfigureAwait(false);
                if (workerId is null)
                {
                    await Task.Delay(PollInterval, clock, timeout.Token).ConfigureAwait(false);
                    continue;
                }

                switch (await SendAsync(request, workerId, proxyToken).ConfigureAwait(false))
                {
                    case SendOutcome.Sent:
                        metrics.RecordAssignWait(clock.GetElapsedTime(started), "assigned");
                        LogAssigned(request.SessionId, workerId);
                        var identity = "visitor_" + (request.Visitor.VisitorId ?? request.SessionId).ToString("N");
                        return new AssignResult(workerId, options.Value.VisitorLiveKitUrl, tokens.VisitorToken(request.SessionId, identity));
                    case SendOutcome.Failed:
                        metrics.RecordAssignWait(clock.GetElapsedTime(started), "failed");
                        return null;
                    default:
                        LogWorkerGone(workerId);
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            metrics.RecordAssignWait(clock.GetElapsedTime(started), "timeout");
            LogNoWorker(request.SessionId, request.Region);
            return null;
        }
    }

    private enum SendOutcome
    {
        Sent,
        NoQueue,
        Failed,
    }

    /// <summary>Sends AssignSession to a taken worker. Not tied to the caller's token: once taken, the worker is either sent the session or dropped.</summary>
    private async Task<SendOutcome> SendAsync(AssignRequest request, string workerId, string? proxyToken)
    {
        using var publish = new CancellationTokenSource(PublishTimeout);
        try
        {
            if (!await publisher.PublishAsync(string.Empty, QueueFor(workerId), Build(request, workerId, proxyToken), mandatory: true, MessageExpiry,
                    publish.Token).ConfigureAwait(false))
            {
                return SendOutcome.NoQueue;
            }
        }
        catch (Exception ex)
        {
            // Broker down, nack or no confirm in time: the worker may or may not have the session (see the class summary).
            LogPublishFailed(workerId, ex.GetType().Name);
            return SendOutcome.Failed;
        }

        try
        {
            await pool.RecordAssignmentAsync(request.Region,
                new WorkerAssignmentRecord(request.SessionId, request.TenantId, workerId, clock.GetUtcNow()), CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is StackExchange.Redis.RedisException or TimeoutException)
        {
            // The worker has the session; only heartbeat-loss tracking is lost for it.
            LogRecordFailed(request.SessionId, ex.GetType().Name);
        }

        return SendOutcome.Sent;
    }

    public AssignSession Build(AssignRequest request, string workerId, string? egressProxyToken = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var o = options.Value;
        var visitor = request.Visitor;
        return new AssignSession(
            appId: request.AppId,
            channel: AssignRequestRules.ParseChannel(request.Channel)
                ?? throw new ArgumentException("Unknown channel.", nameof(request)),
            correlationId: request.SessionId,
            credentialRef: request.CredentialRef,
            egressProxyToken: egressProxyToken,
            featureFlags: request.FeatureFlags,
            languageHint: request.Language,
            limits: new Limits(idleSeconds: o.SessionIdleSeconds, maxMinutes: request.MaxMinutes),
            livekit: new Livekit(tokens.AgentToken(request.SessionId, workerId, request.MaxMinutes), TokenMinter.RoomFor(request.SessionId),
                o.LiveKitUrl),
            mapVersionId: request.MapVersionId,
            meeting: null,
            messageId: Guid.CreateVersion7(),
            modelRouting: new ModelRouting(fast: o.FastModel, strong: o.StrongModel),
            personaId: request.PersonaId,
            schemaVersion: SchemaVersion,
            sentAt: clock.GetUtcNow(),
            sessionId: request.SessionId,
            tenantId: request.TenantId,
            visitor: new Visitor(visitor.Company, null, visitor.Email, visitor.Name, visitor.VisitorId ?? Guid.Empty),
            workerToken: tokens.WorkerToken(request.SessionId, request.TenantId, workerId, request.MaxMinutes));
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Granting egress to session {SessionId} failed ({Error})")]
    private partial void LogGrantFailed(Guid sessionId, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Revoking the egress grant of session {SessionId} failed ({Error})")]
    private partial void LogRevokeFailed(Guid sessionId, string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "Session {SessionId} assigned to worker {WorkerId}")]
    private partial void LogAssigned(Guid sessionId, string workerId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Worker {WorkerId} had no queue; trying the next one")]
    private partial void LogWorkerGone(string workerId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "No ready worker in {Region} for session {SessionId} before the timeout")]
    private partial void LogNoWorker(Guid sessionId, string region);

    [LoggerMessage(Level = LogLevel.Error, Message = "Sending the session to worker {WorkerId} failed ({Error}); the worker is dropped from the pool")]
    private partial void LogPublishFailed(string workerId, string error);

    [LoggerMessage(Level = LogLevel.Error, Message = "Session {SessionId} was sent but its assignment was not recorded ({Error})")]
    private partial void LogRecordFailed(Guid sessionId, string error);
}
