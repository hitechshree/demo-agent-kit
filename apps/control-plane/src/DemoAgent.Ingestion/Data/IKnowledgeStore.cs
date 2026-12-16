namespace DemoAgent.Ingestion.Data;

/// <summary>
/// Knowledge tables as the Ingestion service sees them. Every call runs as the app role with <c>app.tenant_id</c> set to
/// <paramref name="tenantId"/> from the message, so row-level security applies (hard rule 7).
/// </summary>
internal interface IKnowledgeStore
{
    /// <summary>
    /// Marks a <c>pending</c> source (or one left <c>ingesting</c> by a crash) as <c>ingesting</c> and returns it; null
    /// when it is gone or already finished (a duplicate message).
    /// </summary>
    Task<SourceRecord?> ClaimAsync(Guid tenantId, Guid sourceId, CancellationToken ct);

    /// <summary>content_hash values already stored for the source.</summary>
    Task<IReadOnlySet<string>> ExistingHashesAsync(Guid tenantId, Guid sourceId, CancellationToken ct);

    /// <summary>
    /// In one transaction: deletes the source's chunks whose hash is not in <paramref name="keep"/>, inserts
    /// <paramref name="added"/>, and marks the source <c>ready</c> with its chunk count. Returns the count, or null when
    /// the source was deleted meanwhile.
    /// </summary>
    Task<int?> ReplaceAsync(Guid tenantId, Guid sourceId, IReadOnlyCollection<string> keep, IReadOnlyList<NewChunk> added,
        CancellationToken ct);

    /// <summary>Marks the source <c>error</c> with a short, safe message.</summary>
    Task FailAsync(Guid tenantId, Guid sourceId, string error, CancellationToken ct);

    /// <summary>
    /// Sweeper (ADR 0040): if the source is still <c>ingesting</c> since before <paramref name="stuckBefore"/>, resets it
    /// to <c>pending</c> and counts a retry, or, once <paramref name="maxRetries"/> retries were used, marks it
    /// <c>error</c> with <paramref name="error"/>. Skipped when a run claimed it meanwhile or it is gone.
    /// </summary>
    Task<StuckOutcome> ResetStuckAsync(Guid tenantId, Guid sourceId, DateTimeOffset stuckBefore, int maxRetries, string error,
        CancellationToken ct);

    /// <summary>
    /// Undoes <see cref="ResetStuckAsync"/> when the re-enqueue failed: a source still <c>pending</c> goes back to
    /// <c>ingesting</c> since <paramref name="stuckSince"/> (so the next sweep finds it) and the retry is not counted.
    /// </summary>
    Task RestoreStuckAsync(Guid tenantId, Guid sourceId, DateTimeOffset stuckSince, CancellationToken ct);
}
