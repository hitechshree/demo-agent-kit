using System.Text.Json;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Jobs;

/// <summary>
/// Applies a worker's <see cref="JobUpdate"/> to core.jobs under the caller's tenant (RLS): only allowed status changes,
/// clamped progress, bounded error text, alerts computed from the result. Returns false for an unknown job or a
/// transition that is not allowed (late or repeated updates change nothing).
/// </summary>
public sealed partial class JobProgressRecorder(DemoAgentDb db, TimeProvider clock, ILogger<JobProgressRecorder> logger)
{
    public const int MaxResultBytes = 512 * 1024;
    private const int MaxErrorChars = 500;
    private static readonly JsonSerializerOptions Snake = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public async Task<bool> RecordAsync(Guid jobId, JobUpdate update, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(update);
        var job = await db.Jobs.FirstOrDefaultAsync(j => j.Id == jobId, ct).ConfigureAwait(false);
        if (job is null || !JobTransitions.CanMove(job.Status, update.Status))
        {
            return false;
        }

        var now = clock.GetUtcNow();
        var entry = db.Entry(job);
        entry.Property(j => j.Status).CurrentValue = update.Status;
        entry.Property(j => j.UpdatedAt).CurrentValue = now;
        if (job.StartedAt is null && update.Status != JobStatuses.Queued)
        {
            entry.Property(j => j.StartedAt).CurrentValue = now;
        }

        if (update.Progress is not null)
        {
            entry.Property(j => j.Progress).CurrentValue = JsonSerializer.SerializeToDocument(update.Progress.Clamped(), Snake);
        }

        if (JobStatuses.Final.Contains(update.Status))
        {
            entry.Property(j => j.FinishedAt).CurrentValue = now;
            entry.Property(j => j.Error).CurrentValue = update.Error is null ? null : update.Error[..Math.Min(MaxErrorChars, update.Error.Length)];
            if (update.DraftMapId is { } draft && await db.ProductMaps.AnyAsync(m => m.Id == draft && m.AppId == job.AppId, ct).ConfigureAwait(false))
            {
                entry.Property(j => j.DraftMapId).CurrentValue = draft;
            }
        }

        if (update.Result is { ValueKind: JsonValueKind.Object } result && result.GetRawText().Length <= MaxResultBytes)
        {
            var alerts = JobAlerts.From(result);
            var stored = new Dictionary<string, object?> { ["report"] = result, ["alerts"] = alerts };
            entry.Property(j => j.Result).CurrentValue = JsonSerializer.SerializeToDocument(stored, Snake);
            foreach (var alert in alerts)
            {
                LogAlert(logger, job.Id, job.AppId, alert.Kind);
            }
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId} of app {AppId} raised alert {Kind}.")]
    private static partial void LogAlert(ILogger logger, Guid jobId, Guid appId, string kind);
}
