using DemoAgent.Ingestion.Data;

namespace DemoAgent.Ingestion.Sweeping;

/// <summary>
/// One sweep for sources stuck in <c>ingesting</c> (B-006, ADR 0047): find them across tenants (ops role, ids only),
/// then per source, under RLS with the row's tenant, reset it to <c>pending</c> and re-enqueue it, or mark it
/// <c>error</c> once its retries are used up. A failed re-enqueue puts the source back so the next sweep retries it
/// without counting a retry. One bad source never stops the sweep.
/// </summary>
internal sealed partial class IngestSweeper(IStuckSourceFinder finder, IKnowledgeStore store, IIngestRequeue queue,
    IngestSweepOptions options, TimeProvider clock, ILogger<IngestSweeper> logger)
{
    public async Task<IngestSweepResult> RunAsync(CancellationToken ct)
    {
        var stuckBefore = clock.GetUtcNow() - options.StuckTimeout;
        var stuck = await finder.FindAsync(stuckBefore, options.BatchSize, ct).ConfigureAwait(false);
        var error = $"Ingestion stopped without finishing {options.MaxRetries + 1} times; check the source and ingest it again.";
        int requeued = 0, failed = 0, skipped = 0, requeueFailed = 0;
        foreach (var source in stuck)
        {
            try
            {
                var outcome = await store.ResetStuckAsync(source.TenantId, source.SourceId, stuckBefore, options.MaxRetries, error, ct)
                    .ConfigureAwait(false);
                switch (outcome)
                {
                    case StuckOutcome.Requeued when await RequeueAsync(source, stuckBefore, ct).ConfigureAwait(false):
                        requeued++;
                        break;
                    case StuckOutcome.Requeued:
                        requeueFailed++;
                        break;
                    case StuckOutcome.Failed:
                        LogGaveUp(source.SourceId, options.MaxRetries);
                        failed++;
                        break;
                    default:
                        skipped++;
                        break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogSourceFailed(source.SourceId, ex.GetType().Name, ex);
                skipped++;
            }
        }

        if (stuck.Count > 0)
        {
            LogSwept(requeued, failed, skipped, requeueFailed);
        }

        return new IngestSweepResult(requeued, failed, skipped, requeueFailed);
    }

    private async Task<bool> RequeueAsync(StuckSource source, DateTimeOffset stuckBefore, CancellationToken ct)
    {
        bool routed;
        try
        {
            routed = await queue.EnqueueAsync(source.TenantId, source.SourceId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogRequeueError(source.SourceId, ex.GetType().Name);
            routed = false;
        }

        if (routed)
        {
            LogRequeued(source.SourceId);
            return true;
        }

        // Not on the queue: back to ingesting (already past the timeout) so the next sweep tries again.
        await store.RestoreStuckAsync(source.TenantId, source.SourceId, stuckBefore, CancellationToken.None).ConfigureAwait(false);
        return false;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Knowledge source {SourceId} was stuck in ingesting; reset to pending and re-enqueued")]
    private partial void LogRequeued(Guid sourceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Knowledge source {SourceId} was stuck in ingesting after {Retries} retries; marked error")]
    private partial void LogGaveUp(Guid sourceId, int retries);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Knowledge source {SourceId} could not be re-enqueued ({Error}); the next sweep retries")]
    private partial void LogRequeueError(Guid sourceId, string error);

    [LoggerMessage(Level = LogLevel.Error, Message = "Sweep of knowledge source {SourceId} failed: {Error}")]
    private partial void LogSourceFailed(Guid sourceId, string error, Exception exception);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Ingestion sweep: {Requeued} re-enqueued, {Failed} marked error, {Skipped} skipped, {RequeueFailed} not re-enqueued")]
    private partial void LogSwept(int requeued, int failed, int skipped, int requeueFailed);
}
