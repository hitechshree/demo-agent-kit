using DemoAgent.Orchestrator.Assignment;
using DemoAgent.Orchestrator.Pool;
using DemoAgent.Orchestrator.Tokens;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Messaging;
using Microsoft.Extensions.Options;

namespace DemoAgent.Orchestrator.Explore;

/// <summary>
/// Hands an explore or replay job to a ready explore worker (ADR 0043): take one from <c>workers:explore:&lt;region&gt;</c>,
/// mint its job token, send <c>AssignExplore</c> on its own queue <c>worker.&lt;id&gt;</c> (default exchange, mandatory,
/// confirmed), as <see cref="AssignmentService"/> does for sessions. A worker whose queue is gone is skipped; while none
/// is ready the pool is polled until ASSIGN_TIMEOUT_MS, then the answer is null and the job stays queued in Core.Api
/// (offered again by its dispatch sweep). After an unconfirmed publish the worker may hold the job, so the answer is
/// "assigned unknown" (null) and the worker is never offered again (one worker, one job).
/// </summary>
public sealed partial class ExploreAssignmentService(IExplorePool pool, IMessagePublisher publisher, TokenMinter tokens,
    IOptions<OrchestratorOptions> options, TimeProvider clock, ILogger<ExploreAssignmentService> logger)
{
    /// <summary>An AssignExplore nobody consumed by then is stale; the job is offered again by Core.Api.</summary>
    public static readonly TimeSpan MessageExpiry = TimeSpan.FromSeconds(60);

    public async Task<ExploreAssignResult?> AssignAsync(ExploreAssignRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(options.Value.AssignTimeoutMs));
        try
        {
            while (true)
            {
                var workerId = await pool.TakeReadyAsync(request.Region, timeout.Token).ConfigureAwait(false);
                if (workerId is null)
                {
                    await Task.Delay(AssignmentService.PollInterval, clock, timeout.Token).ConfigureAwait(false);
                    continue;
                }

                bool routed;
                using (var publish = new CancellationTokenSource(AssignmentService.PublishTimeout))
                {
                    try
                    {
                        routed = await publisher.PublishAsync(string.Empty, AssignmentService.QueueFor(workerId), Build(request, workerId),
                            mandatory: true, MessageExpiry, publish.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        LogPublishFailed(workerId, request.JobId, ex.GetType().Name);
                        return null;
                    }
                }

                if (routed)
                {
                    LogAssigned(request.JobId, workerId);
                    return new ExploreAssignResult(workerId);
                }

                LogWorkerGone(workerId);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            LogNoWorker(request.JobId, request.Region);
            return null;
        }
    }

    public AssignExplore Build(ExploreAssignRequest request, string workerId)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new AssignExplore(
            appId: request.AppId,
            correlationId: request.JobId,
            jobId: request.JobId,
            kind: ExploreAssignRequest.ParseKind(request.Kind) ?? throw new ArgumentException("Unknown kind.", nameof(request)),
            messageId: Guid.CreateVersion7(),
            schemaVersion: AssignmentService.SchemaVersion,
            sentAt: clock.GetUtcNow(),
            tenantId: request.TenantId,
            workerToken: tokens.ExploreToken(request.JobId, request.TenantId, workerId));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId} assigned to explore worker {WorkerId}")]
    private partial void LogAssigned(Guid jobId, string workerId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Explore worker {WorkerId} had no queue; trying the next one")]
    private partial void LogWorkerGone(string workerId);

    [LoggerMessage(Level = LogLevel.Information, Message = "No ready explore worker in {Region} for job {JobId}; it stays queued")]
    private partial void LogNoWorker(Guid jobId, string region);

    [LoggerMessage(Level = LogLevel.Error, Message = "Sending job {JobId} to explore worker {WorkerId} failed ({Error}); the worker is dropped")]
    private partial void LogPublishFailed(string workerId, Guid jobId, string error);
}
