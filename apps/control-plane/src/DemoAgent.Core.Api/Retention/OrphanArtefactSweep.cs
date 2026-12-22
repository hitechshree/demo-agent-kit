using DemoAgent.Shared.Storage;

namespace DemoAgent.Core.Api.Retention;

/// <summary>
/// Deletes object-store folders <c>tenants/&lt;tenant&gt;/sessions/&lt;session&gt;/</c> whose session row no longer
/// exists (screenshots and other artefacts without a ref, leftovers of failed deletes). A session row is created before
/// its worker uploads anything, so a folder without a row is an orphan; <see cref="Grace"/> still protects folders
/// written in the last day. Object-store failures are logged and retried on the next run.
/// </summary>
public sealed partial class OrphanArtefactSweep(IRetentionStore store, IObjectStore objects, TimeProvider clock, ILogger logger)
{
    public static readonly TimeSpan Grace = TimeSpan.FromHours(24);

    /// <summary>Objects listed per tenant and run, so one large tenant cannot make a run unbounded.</summary>
    public const int MaxObjectsScanned = 10_000;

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

    /// <summary>Newest modification time per session folder of the tenant.</summary>
    private async Task<Dictionary<Guid, DateTimeOffset>> ScanAsync(Guid tenantId, CancellationToken ct)
    {
        var newest = new Dictionary<Guid, DateTimeOffset>();
        var scanned = 0;
        await foreach (var item in objects.ListAsync(ObjectKeys.TenantSessions(tenantId), ct).ConfigureAwait(false))
        {
            if (++scanned > MaxObjectsScanned)
            {
                break;
            }

            if (ObjectKeys.SessionIdOf(item.Key, tenantId) is not { } sessionId)
            {
                continue;
            }

            newest[sessionId] = newest.TryGetValue(sessionId, out var seen) && seen > item.LastModified ? seen : item.LastModified;
        }

        return newest;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Retention: listing artefacts of tenant {TenantId} failed ({Error}); retried next run")]
    private partial void LogScanFailed(Guid tenantId, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Retention: orphan artefacts of session {SessionId} could not be deleted ({Error}); retried next run")]
    private partial void LogDeleteFailed(Guid sessionId, string error);
}
