namespace DemoAgent.Ingestion.Data;

/// <summary>What the sweeper did with a source it found stuck in <c>ingesting</c> (ADR 0040).</summary>
internal enum StuckOutcome
{
    /// <summary>A run claimed it meanwhile, it finished, or it was deleted: nothing changed.</summary>
    Skipped,

    /// <summary>Reset to <c>pending</c>; the caller re-enqueues it.</summary>
    Requeued,

    /// <summary>Retries used up: marked <c>error</c>.</summary>
    Failed,
}
