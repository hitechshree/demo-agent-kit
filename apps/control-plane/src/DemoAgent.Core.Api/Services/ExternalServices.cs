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

/// <summary>Result of a worker-less login check of a target app.</summary>
internal sealed record LoginTestResult(bool Ok, string? ScreenshotUrl, string Message);

/// <summary>Result of running a playbook once in a worker.</summary>
internal sealed record PlaybookTestResult(bool Ok, string? RecordingUrl, string Message);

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

/// <summary>Short-lived browser jobs and media previews run outside Core.Api.</summary>
internal interface IAgentJobs
{
    Task<LoginTestResult> TestLoginAsync(TargetApp app, CancellationToken ct);

    Task<PlaybookTestResult> TestPlaybookAsync(Playbook playbook, CancellationToken ct);

    Task<Uri> PreviewVoiceAsync(Persona persona, string text, string language, CancellationToken ct);
}

/// <summary>Queues a knowledge source for the Ingestion service (task 1.8).</summary>
internal interface IIngestionQueue
{
    Task EnqueueAsync(Guid tenantId, Guid sourceId, CancellationToken ct);
}
