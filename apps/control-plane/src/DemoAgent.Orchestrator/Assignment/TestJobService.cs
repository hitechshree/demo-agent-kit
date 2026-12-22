using System.Text.Json;
using DemoAgent.Orchestrator.Pool;
using DemoAgent.Orchestrator.Tokens;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Messaging;
using Microsoft.Extensions.Options;

namespace DemoAgent.Orchestrator.Assignment;

/// <summary>A test job from Core.Api (ADR 0041): the job, its tenant and app, and the spec the worker validates.</summary>
public sealed record TestJobRequest(Guid JobId, Guid TenantId, Guid AppId, string Kind, string Region, JsonElement Spec);

/// <summary>
/// Hands a test job (login check, playbook test) to one ready worker of the region (ADR 0041): the same take-and-send
/// path as AssignSession (<see cref="AssignmentService"/>), with a <c>RunTestJob</c> message and a job-scoped worker token
/// instead of a session. No assignment record is kept: the worker exits after the job (hard rule 6 by analogy: one
/// worker, one browser context) and the job times out in Core.Api if it never reports.
/// </summary>
public sealed partial class TestJobService(IWorkerPool pool, IMessagePublisher publisher, TokenMinter tokens,
    IOptions<OrchestratorOptions> options, TimeProvider clock, ILogger<TestJobService> logger)
{
    public static readonly string[] Kinds = ["test_login", "test_playbook"];

    /// <summary>A validation problem, or null when the request is acceptable.</summary>
    public static string? Problem(TestJobRequest? request, string region) => request switch
    {
        null => "The body is required.",
        _ when request.JobId == Guid.Empty || request.TenantId == Guid.Empty || request.AppId == Guid.Empty => "Ids are required.",
        _ when !Kinds.Contains(request.Kind) => "kind must be test_login or test_playbook.",
        _ when request.Spec.ValueKind != JsonValueKind.Object => "spec must be an object.",
        _ when !string.Equals(request.Region, region, StringComparison.Ordinal) => "This Orchestrator serves another region.",
        _ => null,
    };

    /// <summary>The worker that took the job, or null when none was ready before the timeout or the send failed.</summary>
    public async Task<string?> DispatchAsync(TestJobRequest request, CancellationToken ct)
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

                using var publish = new CancellationTokenSource(AssignmentService.PublishTimeout);
                try
                {
                    if (await publisher.PublishAsync(string.Empty, AssignmentService.QueueFor(workerId), Build(request, workerId),
                            mandatory: true, AssignmentService.MessageExpiry, publish.Token).ConfigureAwait(false))
                    {
                        LogSent(request.JobId, workerId);
                        return workerId;
                    }
                }
                catch (Exception ex)
                {
                    LogPublishFailed(workerId, ex.GetType().Name);
                    return null;
                }
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            LogNoWorker(request.JobId, request.Region);
            return null;
        }
    }

    public RunTestJob Build(TestJobRequest request, string workerId)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new RunTestJob(
            appId: request.AppId,
            correlationId: request.JobId,
            jobId: request.JobId,
            kind: request.Kind == "test_login" ? RunTestJobKind.Test_login : RunTestJobKind.Test_playbook,
            messageId: Guid.CreateVersion7(),
            schemaVersion: AssignmentService.SchemaVersion,
            sentAt: clock.GetUtcNow(),
            spec: request.Spec,
            tenantId: request.TenantId,
            workerToken: tokens.JobToken(request.JobId, request.TenantId, workerId));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Test job {JobId} sent to worker {WorkerId}")]
    private partial void LogSent(Guid jobId, string workerId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "No ready worker in {Region} for test job {JobId} before the timeout")]
    private partial void LogNoWorker(Guid jobId, string region);

    [LoggerMessage(Level = LogLevel.Error, Message = "Sending a test job to worker {WorkerId} failed ({Error}); the worker is dropped from the pool")]
    private partial void LogPublishFailed(string workerId, string error);
}
