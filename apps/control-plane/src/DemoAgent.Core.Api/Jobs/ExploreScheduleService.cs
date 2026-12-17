using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Data.Entities;
using Npgsql;

namespace DemoAgent.Core.Api.Jobs;

/// <summary>
/// Job skeleton for the weekly explorer re-run and the nightly playbook replay (ADR 0031). Off unless
/// EXPLORE_SCHEDULE_ENABLED=true. Every hour it lists apps across tenants through the ops role (the only cross-tenant
/// query here; tenant ids come from the rows themselves), inserts the due jobs as <c>trigger=schedule</c> and offers them
/// to the <see cref="IExploreDispatcher"/>. The partial unique index keeps it at one active job per app and kind even
/// with several replicas.
/// </summary>
public sealed partial class ExploreScheduleService(
    OpsDataSource ops, IExploreDispatcher dispatcher, TimeProvider clock, ILogger<ExploreScheduleService> logger)
    : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    internal const string CandidatesSql = """
        SELECT a.tenant_id, a.id,
          EXISTS (SELECT 1 FROM core.product_maps m WHERE m.app_id = a.id AND m.status = 'published'),
          (SELECT count(*) FROM core.playbooks p WHERE p.app_id = a.id AND p.status = 'published')::int,
          (SELECT max(j.created_at) FROM core.jobs j WHERE j.app_id = a.id AND j.kind = 'explore' AND j.trigger = 'schedule'),
          (SELECT max(j.created_at) FROM core.jobs j WHERE j.app_id = a.id AND j.kind = 'playbook_replay' AND j.trigger = 'schedule'),
          ARRAY(SELECT j.kind FROM core.jobs j WHERE j.app_id = a.id AND j.status IN ('queued','running'))
        FROM core.target_apps a
        WHERE a.status <> 'disabled'
        """;

    internal const string InsertSql = """
        INSERT INTO core.jobs (id, tenant_id, app_id, kind, status, trigger, created_at, updated_at)
        VALUES ($1, $2, $3, $4, 'queued', 'schedule', $5, $5)
        ON CONFLICT DO NOTHING
        """;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, clock);
        do
        {
            try
            {
                await RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException or TimeoutException)
            {
                LogFailed(logger, ex.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    /// <summary>One scheduling pass; returns the number of jobs created.</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        var candidates = new List<ScheduleCandidate>();
        await using (var command = ops.CreateCommand(CandidatesSql))
        {
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                candidates.Add(new ScheduleCandidate(reader.GetGuid(0), reader.GetGuid(1), reader.GetBoolean(2), reader.GetInt32(3),
                    reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4),
                    reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5),
                    reader.GetFieldValue<string[]>(6)));
            }
        }

        var now = clock.GetUtcNow();
        var created = 0;
        foreach (var (app, kind) in ExploreSchedule.Due(candidates, now))
        {
            var job = new Job { Id = Guid.CreateVersion7(), TenantId = app.TenantId, AppId = app.AppId, Kind = kind, Trigger = "schedule",
                CreatedAt = now, UpdatedAt = now };
            await using var insert = ops.CreateCommand(InsertSql);
            insert.Parameters.Add(new NpgsqlParameter { Value = job.Id });
            insert.Parameters.Add(new NpgsqlParameter { Value = job.TenantId });
            insert.Parameters.Add(new NpgsqlParameter { Value = job.AppId });
            insert.Parameters.Add(new NpgsqlParameter { Value = kind });
            insert.Parameters.Add(new NpgsqlParameter { Value = now });
            if (await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1)
            {
                created++;
                await dispatcher.DispatchAsync(job, ct).ConfigureAwait(false);
            }
        }

        LogPass(logger, candidates.Count, created);
        return created;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Explore schedule: {Apps} apps checked, {Created} jobs queued.")]
    private static partial void LogPass(ILogger logger, int apps, int created);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Explore schedule pass failed ({Error}); retrying next hour.")]
    private static partial void LogFailed(ILogger logger, string error);
}
