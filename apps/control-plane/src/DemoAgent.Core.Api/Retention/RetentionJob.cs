using DemoAgent.Shared.Storage;

namespace DemoAgent.Core.Api.Retention;

/// <summary>
/// Deletes what a tenant's <c>data_retention_days</c> no longer allows (02-database.md section 4, ADR 0028, 0042). Per
/// tenant: every session requested before the cutoff (first its whole object-store folder
/// <c>tenants/&lt;tenant&gt;/sessions/&lt;session&gt;/</c>, then brief, events, meeting rows and the session row), visitors
/// left without sessions, and orphan artefact folders. Then, across tenants: meeting URLs 24 h after the bot left, and
/// <c>session_events</c> partitions older than the longest retention. A session whose artefacts cannot be deleted keeps
/// its row, so the next run retries (no orphaned recordings). Artefact refs outside the session's folder are never
/// deleted (logged).
/// </summary>
public sealed partial class RetentionJob(IRetentionStore store, IObjectStore objects, TimeProvider clock, ILogger<RetentionJob> logger)
{
    public const int BatchSize = 200;

    /// <summary>Upper bound of batches per tenant and run, so one tenant cannot starve the others.</summary>
    public const int MaxBatchesPerTenant = 50;

    /// <summary>Visitors without sessions deleted per tenant and run.</summary>
    public const int MaxVisitorsPerTenant = 1000;

    /// <summary>meeting_url_enc is deleted this long after left_at (02-database.md section 4).</summary>
    public static readonly TimeSpan MeetingUrlRetention = TimeSpan.FromHours(24);

    private readonly OrphanArtefactSweep _orphans = new(store, objects, clock, logger);

    public async Task<RetentionResult> RunAsync(CancellationToken ct)
    {
        var tenants = await store.ListTenantsAsync(ct).ConfigureAwait(false);
        var totals = new RetentionResult(0, 0, 0, 0);
        foreach (var tenant in tenants)
        {
            // One failing tenant must not stop the purge of the others; it is retried next run.
            try
            {
                totals = totals.Add(await PurgeTenantFullyAsync(tenant, ct).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogTenantFailed(tenant.TenantId, ex.GetType().Name);
            }
        }

        var now = clock.GetUtcNow();
        var meetingUrls = await store.PurgeMeetingUrlsAsync(now - MeetingUrlRetention, ct).ConfigureAwait(false);
        await store.DeleteExpiredOAuthStatesAsync(now, ct).ConfigureAwait(false);
        IReadOnlyList<string> partitions = tenants.Count == 0
            ? []
            : await store.DropSessionEventPartitionsAsync(now - TimeSpan.FromDays(tenants.Max(t => t.RetentionDays)), ct)
                .ConfigureAwait(false);
        totals = totals.Add(new RetentionResult(0, 0, 0, 0, MeetingUrls: meetingUrls, Partitions: partitions.Count));

        LogRun(totals.Tenants, totals.Sessions, totals.Artefacts, totals.SkippedSessions);
        LogRunExtra(totals.Visitors, totals.OrphanSessions, totals.OrphanArtefacts, totals.MeetingUrls, totals.Partitions);
        return totals;
    }

    private async Task<RetentionResult> PurgeTenantFullyAsync(TenantRetention tenant, CancellationToken ct)
    {
        var cutoff = clock.GetUtcNow() - TimeSpan.FromDays(tenant.RetentionDays);
        var totals = await PurgeTenantAsync(tenant.TenantId, cutoff, ct).ConfigureAwait(false);
        var visitors = await store.DeleteOrphanVisitorsAsync(tenant.TenantId, cutoff, MaxVisitorsPerTenant, ct).ConfigureAwait(false);
        totals = totals.Add(new RetentionResult(0, 0, 0, 0, Visitors: visitors));
        return totals.Add(await _orphans.RunAsync(tenant.TenantId, ct).ConfigureAwait(false));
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

    /// <summary>
    /// Deletes the session's whole folder (recording, transcript, action log, screenshots: also objects without a ref).
    /// Returns the number of objects deleted, or null when that failed (the session is then kept for the next run).
    /// </summary>
    private async Task<int?> DeleteArtefactsAsync(Guid tenantId, ExpiredSession session, CancellationToken ct)
    {
        if (session.ArtefactRefs.Any(r => !IsOwnRef(r, tenantId, session.SessionId)))
        {
            LogForeignRef(session.SessionId);
        }

        try
        {
            return await objects.DeletePrefixAsync(ObjectKeys.SessionFolder(tenantId, session.SessionId), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (OrphanArtefactSweep.IsStoreFailure(ex))
        {
            LogArtefactFailed(session.SessionId, ex.GetType().Name);
            return null;
        }
    }

    /// <summary>True for a key inside the session's own folder, without traversal.</summary>
    public static bool IsOwnRef(string? reference, Guid tenantId, Guid sessionId) =>
        reference is { Length: > 0 and <= 500 } r
        && r.StartsWith(ObjectKeys.SessionFolder(tenantId, sessionId), StringComparison.Ordinal)
        && !r.Contains("..", StringComparison.Ordinal) && !r.Contains('\\', StringComparison.Ordinal);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Retention run: {Tenants} tenants, {Sessions} sessions and {Artefacts} artefacts deleted, {Skipped} sessions kept for retry")]
    private partial void LogRun(int tenants, int sessions, int artefacts, int skipped);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Retention run: {Visitors} visitors, {OrphanSessions} orphan folders ({OrphanArtefacts} objects), {MeetingUrls} meeting URLs, {Partitions} event partitions deleted")]
    private partial void LogRunExtra(int visitors, int orphanSessions, int orphanArtefacts, int meetingUrls, int partitions);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Retention: artefacts of session {SessionId} could not be deleted ({Error}); kept for retry")]
    private partial void LogArtefactFailed(Guid sessionId, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Retention: tenant {TenantId} failed ({Error}); retried next run")]
    private partial void LogTenantFailed(Guid tenantId, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Retention: session {SessionId} has an artefact ref outside its folder; not deleted")]
    private partial void LogForeignRef(Guid sessionId);
}
