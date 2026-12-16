using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Core.Api.Decks;
using DemoAgent.Core.Api.Services;

namespace DemoAgent.IntegrationTests.Api;

/// <summary>Fakes for the services Core.Api calls but does not own; each records its calls.</summary>
internal sealed class FakeServices : IWorkerAssigner, ISessionControl, IAgentJobs, IIngestionQueue, IDeckRenderQueue
{
    public bool HasCapacity { get; set; } = true;

    public List<WorkerRequest> Assigned { get; } = [];

    public List<(Guid Session, string Reason)> Ended { get; } = [];

    public List<Guid> Enqueued { get; } = [];

    public List<Guid> DecksQueued { get; } = [];

    /// <summary>When set, deck rendering answers like a broker that is down (503).</summary>
    public bool DeckQueueDown { get; set; }

    public Task<WorkerAssignment?> AssignAsync(WorkerRequest request, CancellationToken ct)
    {
        lock (Assigned)
        {
            Assigned.Add(request);
        }

        return Task.FromResult(HasCapacity ? new WorkerAssignment("w-1", "wss://lk.test", "visitor-token") : null);
    }

    public Task EndAsync(Guid tenantId, Guid sessionId, string reason, CancellationToken ct)
    {
        lock (Ended)
        {
            Ended.Add((sessionId, reason));
        }

        return Task.CompletedTask;
    }

    public Task<LoginTestResult> TestLoginAsync(TargetApp app, CancellationToken ct) =>
        Task.FromResult(new LoginTestResult(true, null, "Signed in."));

    public Task<PlaybookTestResult> TestPlaybookAsync(Playbook playbook, CancellationToken ct) =>
        Task.FromResult(new PlaybookTestResult(true, null, "Playbook passed."));

    public Task<Uri> PreviewVoiceAsync(Persona persona, string text, string language, CancellationToken ct) =>
        Task.FromResult(new Uri("https://media.test/preview.wav"));

    public Task EnqueueAsync(Guid tenantId, Guid sourceId, CancellationToken ct)
    {
        lock (Enqueued)
        {
            Enqueued.Add(sourceId);
        }

        return Task.CompletedTask;
    }

    public Task EnqueueRenderAsync(Guid tenantId, Guid deckId, CancellationToken ct)
    {
        if (DeckQueueDown)
        {
            throw UnavailableDeckRenderQueue.Unavailable();
        }

        lock (DecksQueued)
        {
            DecksQueued.Add(deckId);
        }

        return Task.CompletedTask;
    }
}
