using DemoAgent.Shared.Storage;

namespace DemoAgent.Core.Api.Retention;

/// <summary>
/// Deletes what a tenant's <c>data_retention_days</c> no longer allows (02-database.md section 4, ADR 0028): for every
/// session requested before the cutoff, first its object-store artefacts, then its brief, events and row. A session
/// whose artefacts cannot be deleted keeps its row, so the next run retries (no orphaned recordings). Only refs inside
/// the session's own folder (<c>tenants/&lt;tenant&gt;/sessions/&lt;session&gt;/</c>) are deleted; anything else is
/// left alone and the row is still removed.
/// </summary>
public sealed partial class RetentionJob(IRetentionStore store, IObjectStore objects, TimeProvider clock, ILogger<RetentionJob> logger)
{
    public const int BatchSize = 200;

    /// <summary>Upper bound of batches per tenant and run, so one tenant cannot starve the others.</summary>
    public const int MaxBatchesPerTenant = 50;

    public async Task<RetentionResult> RunAsync(CancellationToken ct)
    {
        var tenants = await store.ListTenantsAsync(ct).ConfigureAwait(false);
        var totals = new RetentionResult(0, 0, 0, 0);
        foreach (var tenant in tenants)
        {
            var cutoff = clock.GetUtcNow() - TimeSpan.FromDays(tenant.RetentionDays);
            var result = await PurgeTenantAsync(tenant.TenantId, cutoff, ct).ConfigureAwait(false);
            totals = new RetentionResult(totals.Tenants + 1, totals.Sessions + result.Sessions,
                totals.Artefacts + result.Artefacts, totals.SkippedSessions + result.SkippedSessions);
        }

        LogRun(totals.Tenants, totals.Sessions, totals.Artefacts, totals.SkippedSessions);
        return totals;
    }

    private async Task<RetentionResult> PurgeTenantAsync(Guid tenantId, DateTimeOffset cutoff, CancellationToken ct)
    {
        int sessions = 0, artefacts = 0, skipped = 0;
        var skippedIds = new HashSet<Guid>();
        for (var batch = 0; batch < MaxBatchesPerTenant; batch++)
        {
            var expired = await store.ListExpiredSessionsAsync(tenantId, cutoff, BatchSize + skippedIds.Count, ct).ConfigureAwait(false);
            var pending = expired.Where(e => !skippedIds.Contains(e.SessionId)).ToList();
            if (pending.Count == 0)
            {
                break;
            }

            var deletable = new List<Guid>();
            var batchArtefacts = 0;
            foreach (var session in pending)
            {
                var deleted = await DeleteArtefactsAsync(tenantId, session, ct).ConfigureAwait(false);
                if (deleted is null)
                {
                    skippedIds.Add(session.SessionId);
                    skipped++;
                    continue;
                }

                batchArtefacts += deleted.Value;
                deletable.Add(session.SessionId);
            }

            if (deletable.Count > 0)
            {
                sessions += await store.DeleteSessionsAsync(tenantId, deletable, batchArtefacts, ct).ConfigureAwait(false);
                artefacts += batchArtefacts;
            }
        }

        return new RetentionResult(1, sessions, artefacts, skipped);
    }

    /// <summary>Number of artefacts deleted, or null when one failed (the session is then kept for the next run).</summary>
    private async Task<int?> DeleteArtefactsAsync(Guid tenantId, ExpiredSession session, CancellationToken ct)
    {
        var count = 0;
        foreach (var reference in session.ArtefactRefs.Distinct(StringComparer.Ordinal))
        {
            if (!IsOwnRef(reference, tenantId, session.SessionId))
            {
                LogForeignRef(session.SessionId);
                continue;
            }

            try
            {
                await objects.DeleteAsync(reference, ct).ConfigureAwait(false);
                count++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException)
            {
                LogArtefactFailed(session.SessionId, ex.GetType().Name);
                return null;
            }
        }

        return count;
    }

    /// <summary>True for a key inside the session's own folder, without traversal.</summary>
    public static bool IsOwnRef(string? reference, Guid tenantId, Guid sessionId) =>
        reference is { Length: > 0 and <= 500 } r
        && r.StartsWith($"tenants/{tenantId:D}/sessions/{sessionId:D}/", StringComparison.Ordinal)
        && !r.Contains("..", StringComparison.Ordinal) && !r.Contains('\\', StringComparison.Ordinal);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Retention run: {Tenants} tenants, {Sessions} sessions and {Artefacts} artefacts deleted, {Skipped} sessions kept for retry")]
    private partial void LogRun(int tenants, int sessions, int artefacts, int skipped);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Retention: artefact of session {SessionId} could not be deleted ({Error}); kept for retry")]
    private partial void LogArtefactFailed(Guid sessionId, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Retention: session {SessionId} has an artefact ref outside its folder; not deleted")]
    private partial void LogForeignRef(Guid sessionId);
}
