using System.Text.Json;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Jobs;

/// <summary>
/// Applies a worker's <see cref="JobUpdate"/> to core.jobs under the caller's tenant (RLS): only allowed status changes,
/// clamped progress with a percentage, bounded error text, alerts computed from the result. Returns false for an unknown
/// job or a transition that is not allowed (late or repeated updates change nothing). When the job reaches a final
/// status, the <see cref="IJobNotifier"/> is told (finished or failed, with its alerts); a failing notifier never undoes
/// or fails the recording (ADR 0043).
/// </summary>
public sealed partial class JobProgressRecorder(DemoAgentDb db, TimeProvider clock, ILogger<JobProgressRecorder> logger,
    IJobNotifier? notifier = null)
{
    public const int MaxResultBytes = 512 * 1024;
    public const int MaxErrorChars = 500;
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
            entry.Property(j => j.Progress).CurrentValue = JsonSerializer.SerializeToDocument(update.Progress.ForStatus(update.Status), Snake);
        }

        var final = JobStatuses.Final.Contains(update.Status);
        var error = update.Error is null ? null : update.Error[..Math.Min(MaxErrorChars, update.Error.Length)];
        if (final)
        {
            entry.Property(j => j.FinishedAt).CurrentValue = now;
            entry.Property(j => j.Error).CurrentValue = error;
            if (update.DraftMapId is { } draft && await db.ProductMaps.AnyAsync(m => m.Id == draft && m.AppId == job.AppId, ct).ConfigureAwait(false))
            {
                entry.Property(j => j.DraftMapId).CurrentValue = draft;
            }
        }

        IReadOnlyList<JobAlert> alerts = [];
        if (update.Result is { ValueKind: JsonValueKind.Object } result && result.GetRawText().Length <= MaxResultBytes)
        {
            alerts = JobAlerts.From(result);
            var stored = new Dictionary<string, object?> { ["report"] = result, ["alerts"] = alerts };
            entry.Property(j => j.Result).CurrentValue = JsonSerializer.SerializeToDocument(stored, Snake);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        if (final)
        {
            await NotifyAsync(new JobNotice(job.TenantId, job.AppId, job.Id, job.Kind, update.Status, error, alerts), ct)
                .ConfigureAwait(false);
        }

        return true;
    }

    private async Task NotifyAsync(JobNotice notice, CancellationToken ct)
    {
        if (notifier is null)
        {
            return;
        }

        try
        {
            await notifier.NotifyAsync(notice, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogNotifyFailed(logger, notice.JobId, ex.GetType().Name);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Job {JobId}: the alert could not be delivered ({Error}).")]
    private static partial void LogNotifyFailed(ILogger logger, Guid jobId, string error);
}
