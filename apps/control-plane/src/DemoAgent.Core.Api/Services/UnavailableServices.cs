using DemoAgent.Shared.Http;
using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Data.Entities;

namespace DemoAgent.Core.Api.Services;

/// <summary>
/// Defaults until the owning service exists (ADR 0012): each call fails with 503 <c>no_capacity</c> and names the
/// task that provides it. The real adapters replace these registrations; tests use fakes.
/// </summary>
internal sealed class UnavailableServices : IWorkerAssigner, ISessionControl, IAgentJobs, IIngestionQueue
{
    public Task<WorkerAssignment?> AssignAsync(WorkerRequest request, CancellationToken ct) =>
        Task.FromResult<WorkerAssignment?>(null);

    public Task EndAsync(Guid tenantId, Guid sessionId, string reason, CancellationToken ct) =>
        throw Unavailable("Session control", "1.4");

    public Task<LoginTestResult> TestLoginAsync(TargetApp app, CancellationToken ct) =>
        throw Unavailable("Login testing", "1.5");

    public Task<PlaybookTestResult> TestPlaybookAsync(Playbook playbook, CancellationToken ct) =>
        throw Unavailable("Playbook testing", "1.5");

    public Task<Uri> PreviewVoiceAsync(Persona persona, string text, string language, CancellationToken ct) =>
        throw Unavailable("Voice preview", "1.7");

    public Task EnqueueAsync(Guid tenantId, Guid sourceId, CancellationToken ct) =>
        throw Unavailable("Knowledge ingestion", "1.8");

    private static ApiException Unavailable(string what, string task) =>
        new(ErrorCodes.NoCapacity, StatusCodes.Status503ServiceUnavailable, "Service unavailable",
            $"{what} is not available yet (task {task}).");
}
