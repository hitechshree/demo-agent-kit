using DemoAgent.Ingestion.Chunking;
using DemoAgent.Ingestion.Data;
using DemoAgent.Shared.Embeddings;

namespace DemoAgent.Ingestion.Jobs;

/// <summary>
/// One ingestion run (task 1.8): claim the source, read its documents, chunk them, embed only chunks whose content
/// hash is new, then swap the source's chunks and mark it <c>ready</c> in one transaction. Expected failures mark the
/// source <c>error</c> with a safe message; on shutdown the message is redelivered and the run starts again.
/// </summary>
internal sealed partial class IngestionJob(IKnowledgeStore store, DocumentCollector collector, IEmbeddingProvider embeddings,
    Chunker chunker, IngestionLimits limits, ILogger<IngestionJob> logger)
{
    public async Task RunAsync(Guid tenantId, Guid sourceId, CancellationToken ct)
    {
        var source = await store.ClaimAsync(tenantId, sourceId, ct).ConfigureAwait(false);
        if (source is null)
        {
            LogSkipped(sourceId);
            return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(limits.JobTimeout);
        string? error;
        try
        {
            error = await IngestAsync(source, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            error = $"Ingestion took longer than {limits.JobTimeout.TotalMinutes:0} minutes.";
        }
        catch (IngestionException ex)
        {
            error = ex.Message;
        }
        catch (EmbeddingException ex)
        {
            error = "Embedding failed: " + ex.Message;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogUnexpected(sourceId, ex.GetType().Name, ex);
            error = "Ingestion failed unexpectedly; try again.";
        }

        if (error is not null)
        {
            LogFailed(sourceId, error);
            await store.FailAsync(tenantId, sourceId, error, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Returns null on success, else the error to store.</summary>
    private async Task<string?> IngestAsync(SourceRecord source, CancellationToken ct)
    {
        var collected = await collector.CollectAsync(source, ct).ConfigureAwait(false);
        if (collected.Documents.Count == 0)
        {
            return collected.FirstError is null ? "No readable text was found." : "No readable text was found: " + collected.FirstError;
        }

        var chunks = Deduplicate(collected.Documents.SelectMany(chunker.Chunk));
        if (chunks.Count == 0)
        {
            return "No readable text was found.";
        }

        if (chunks.Count > limits.MaxChunksPerSource)
        {
            return $"The source has more than {limits.MaxChunksPerSource} chunks; narrow it with include or exclude globs.";
        }

        var existing = await store.ExistingHashesAsync(source.TenantId, source.Id, ct).ConfigureAwait(false);
        var fresh = chunks.Where(c => !existing.Contains(c.ContentHash)).ToList();
        var vectors = fresh.Count == 0
            ? []
            : await embeddings.EmbedAsync([.. fresh.Select(c => c.EmbeddingInput())], EmbeddingPurpose.Document, ct).ConfigureAwait(false);
        if (vectors.Count != fresh.Count)
        {
            throw new EmbeddingException("The embedding service returned the wrong number of vectors.");
        }

        var added = fresh.Select((c, i) => new NewChunk(c, EmbeddingVectors.ToStored(vectors[i]))).ToList();
        var keep = chunks.Select(c => c.ContentHash).ToList();
        var count = await store.ReplaceAsync(source.TenantId, source.Id, keep, added, ct).ConfigureAwait(false);
        if (count is null)
        {
            LogSkipped(source.Id);
            return null;
        }

        LogIngested(source.Id, collected.Documents.Count, collected.Failed, count.Value, added.Count);
        return null;
    }

    /// <summary>First occurrence of each content hash (the table is unique per source and hash).</summary>
    internal static List<ChunkText> Deduplicate(IEnumerable<ChunkText> chunks)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return [.. chunks.Where(c => seen.Add(c.ContentHash))];
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Knowledge source {SourceId} is gone or already ingested; skipped")]
    private partial void LogSkipped(Guid sourceId);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Knowledge source {SourceId} ingested: {Documents} documents ({Failed} failed), {Chunks} chunks, {Embedded} newly embedded")]
    private partial void LogIngested(Guid sourceId, int documents, int failed, int chunks, int embedded);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Knowledge source {SourceId} failed: {Error}")]
    private partial void LogFailed(Guid sourceId, string error);

    [LoggerMessage(Level = LogLevel.Error, Message = "Knowledge source {SourceId}: unexpected {Error}")]
    private partial void LogUnexpected(Guid sourceId, string error, Exception exception);
}
