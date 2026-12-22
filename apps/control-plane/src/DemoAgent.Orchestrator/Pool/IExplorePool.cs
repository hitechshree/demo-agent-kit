namespace DemoAgent.Orchestrator.Pool;

/// <summary>The ready explore workers (<c>MODE=explore</c>) of one region, kept apart from the session pool (ADR 0043).</summary>
public interface IExplorePool
{
    /// <summary>Takes one ready explore worker whose heartbeat is current, or null when none is ready.</summary>
    Task<string?> TakeReadyAsync(string region, CancellationToken ct);
}
