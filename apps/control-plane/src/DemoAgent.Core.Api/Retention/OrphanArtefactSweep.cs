using System.Collections.Concurrent;
using DemoAgent.Shared.Storage;

namespace DemoAgent.Core.Api.Retention;

/// <summary>
/// Deletes object-store folders <c>tenants/&lt;tenant&gt;/sessions/&lt;session&gt;/</c> whose session row no longer
/// exists (screenshots and other artefacts without a ref, leftovers of failed deletes). A session row is created before
/// its worker uploads anything, so a folder without a row is an orphan; <see cref="Grace"/> still protects folders
/// written in the last day.
/// <para>
/// A run lists at most <see cref="MaxObjectsScanned"/> objects per tenant (plus the rest of the session folder it stopped in, so a
/// folder's newest time is never judged on part of it) and remembers the last key; the next run resumes after it, and once the end
/// of the listing is reached the following run starts over. So every folder is reached within ceil(objects / limit) runs. The
/// marker is kept in memory per process (the job is a singleton): a restart or another replica starts from the beginning again,
/// which only repeats work. A listing failure keeps the marker, so the run is retried from the same point; a failed folder delete
/// is retried on the next pass over the tenant.
/// </para>
/// </summary>
public sealed partial class OrphanArtefactSweep(IRetentionStore store, IObjectStore objects, TimeProvider clock, ILogger logger,
    int maxObjectsScanned = OrphanArtefactSweep.MaxObjectsScanned)
{
    public static readonly TimeSpan Grace = TimeSpan.FromHours(24);

    /// <summary>Objects listed per tenant and run, so one large tenant cannot make a run unbounded.</summary>
    public const int MaxObjectsScanned = 10_000;

    /// <summary>Per tenant, the last key the previous capped run listed; absent when the next run starts from the beginning.</summary>
    private readonly ConcurrentDictionary<Guid, string> _resumeAfter = new();

    public async Task<RetentionResult> RunAsync(Guid tenantId, CancellationToken ct)
    {
        Dictionary<Guid, DateTimeOffset> newest;
        try
        {
            newest = await ScanAsync(tenantId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            LogScanFailed(tenantId, ex.GetType().Name);
            return new RetentionResult(0, 0, 0, 0);
        }

        if (newest.Count == 0)
        {
            return new RetentionResult(0, 0, 0, 0);
        }

        var existing = await store.ExistingSessionsAsync(tenantId, newest.Keys.ToList(), ct).ConfigureAwait(false);
        var threshold = clock.GetUtcNow() - Grace;
        int sessions = 0, artefacts = 0;
        foreach (var (sessionId, modified) in newest)
        {
            if (existing.Contains(sessionId) || modified >= threshold)
            {
                continue;
            }

            try
            {
                artefacts += await objects.DeletePrefixAsync(ObjectKeys.SessionFolder(tenantId, sessionId), ct).ConfigureAwait(false);
                sessions++;
            }
            catch (Exception ex) when (IsStoreFailure(ex))
            {
                LogDeleteFailed(sessionId, ex.GetType().Name);
            }
        }

        if (sessions > 0)
        {
            await store.AuditOrphanArtefactsAsync(tenantId, sessions, artefacts, ct).ConfigureAwait(false);
        }

        return new RetentionResult(0, 0, 0, 0, OrphanSessions: sessions, OrphanArtefacts: artefacts);
    }

    internal static bool IsStoreFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or HttpRequestException;

    /// <summary>
    /// Newest modification time per session folder of the tenant, for the next window of the listing (see the class remarks). Every
    /// folder in the result was listed completely.
    /// </summary>
    private async Task<Dictionary<Guid, DateTimeOffset>> ScanAsync(Guid tenantId, CancellationToken ct)
    {
        var newest = new Dictionary<Guid, DateTimeOffset>();
        var scanned = 0;
        string? lastKey = null;
        Guid? lastSession = null;
        var capped = false;
        var startAfter = _resumeAfter.TryGetValue(tenantId, out var marker) ? marker : null;
        await foreach (var item in objects.ListAsync(ObjectKeys.TenantSessions(tenantId), startAfter, ct).ConfigureAwait(false))
        {
            var sessionId = ObjectKeys.SessionIdOf(item.Key, tenantId);
            // Over the limit, only finish the folder in progress: keys of one folder are contiguous in the ordered listing.
            if (scanned >= maxObjectsScanned && (sessionId is null || sessionId != lastSession))
            {
                capped = true;
                break;
            }

            scanned++;
            lastKey = item.Key;
            if (sessionId is not { } id)
            {
                continue;
            }

            lastSession = id;
            newest[id] = newest.TryGetValue(id, out var seen) && seen > item.LastModified ? seen : item.LastModified;
        }

        if (capped && lastKey is not null)
        {
            _resumeAfter[tenantId] = lastKey;
        }
        else
        {
            _resumeAfter.TryRemove(tenantId, out _);
        }

        return newest;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Retention: listing artefacts of tenant {TenantId} failed ({Error}); retried next run")]
    private partial void LogScanFailed(Guid tenantId, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Retention: orphan artefacts of session {SessionId} could not be deleted ({Error}); retried next run")]
    private partial void LogDeleteFailed(Guid sessionId, string error);
}
