using DemoAgent.Core.Api.Data.Entities;

namespace DemoAgent.Core.Api.Services;

/// <summary>What Core.Api asks the Orchestrator for when a session starts: what the worker needs in AssignSession.</summary>
internal sealed record WorkerRequest(Guid TenantId, Guid SessionId, Guid AppId, string Language, string Channel)
{
    public string Region { get; init; } = "in";

    public Guid MapVersionId { get; init; }

    public Guid PersonaId { get; init; }

    public int MaxMinutes { get; init; } = 30;

    public string CredentialRef { get; init; } = string.Empty;

    public WorkerVisitor Visitor { get; init; } = new(null, null, null, null);

    /// <summary>The target app's url_allowlist, granted to the session on the egress proxy (ADR 0044).</summary>
    public IReadOnlyList<string> UrlAllowlist { get; init; } = [];
}

/// <summary>The visitor as recorded for the session (prefill already applied). Sent to the worker, never logged.</summary>
internal sealed record WorkerVisitor(Guid? VisitorId, string? Name, string? Email, string? Company);

/// <summary>A worker accepted the session: the room to join and the visitor's LiveKit token.</summary>
internal sealed record WorkerAssignment(string WorkerId, string LiveKitUrl, string VisitorToken);

/// <summary>A queued test job (login check or playbook test): poll <c>GET /v1/jobs/{job_id}</c> for the result.</summary>
internal sealed record TestJobStarted(Guid JobId, string Kind, string Status);

/// <summary>What the Orchestrator needs to hand a test job to a ready worker (ADR 0041).</summary>
internal sealed record TestJobRequest(Guid JobId, Guid TenantId, Guid AppId, string Kind, string Region,
    System.Text.Json.JsonElement Spec);

/// <summary>Hands a test job to a ready worker through the Orchestrator (ADR 0041).</summary>
internal interface ITestJobDispatcher
{
    /// <summary>False when no Orchestrator is configured (local/dev/test only).</summary>
    bool Available { get; }

    /// <summary>True when a worker took the job; false when none was ready or the Orchestrator/broker is down.</summary>
    Task<bool> DispatchAsync(TestJobRequest request, CancellationToken ct);
}

/// <summary>Orchestrator: AssignWorkerAsync with a 3 s timeout; null when no warm worker is free.</summary>
internal interface IWorkerAssigner
{
    Task<WorkerAssignment?> AssignAsync(WorkerRequest request, CancellationToken ct);
}

/// <summary>Commands to a live session's worker (end).</summary>
internal interface ISessionControl
{
    Task EndAsync(Guid tenantId, Guid sessionId, string reason, CancellationToken ct);
}

/// <summary>Media previews run outside Core.Api (test jobs: <see cref="ITestJobDispatcher"/>).</summary>
internal interface IAgentJobs
{
    Task<Uri> PreviewVoiceAsync(Persona persona, string text, string language, CancellationToken ct);
}

/// <summary>Queues a knowledge source for the Ingestion service (task 1.8).</summary>
internal interface IIngestionQueue
{
    Task EnqueueAsync(Guid tenantId, Guid sourceId, CancellationToken ct);
}
