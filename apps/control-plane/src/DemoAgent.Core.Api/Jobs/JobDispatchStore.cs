using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Data.Entities;
using Npgsql;

namespace DemoAgent.Core.Api.Jobs;

/// <summary>
/// The cross-tenant job queries of the dispatch path (ADR 0043), through the ops role like the schedule (ADR 0031):
/// the tenant's region, marking a dispatched job running, listing queued jobs to offer again and running jobs whose
/// worker went silent. Tenant ids come from the rows themselves; every statement is parameterised. Only explorer kinds
/// (<c>explore</c>, <c>playbook_replay</c>) are listed: test jobs (ADR 0041) have their own dispatch and timeout.
/// </summary>
public sealed class JobDispatchStore(OpsDataSource ops)
{
    internal const string RegionSql = "SELECT region FROM core.tenants WHERE id = $1";

    internal const string MarkDispatchedSql = """
        UPDATE core.jobs SET status = 'running', started_at = coalesce(started_at, $2), updated_at = $2
        WHERE id = $1 AND status = 'queued'
        """;

    private const string ExplorerKinds = "kind IN ('explore', 'playbook_replay')";

    internal const string QueuedSql = $"""
        SELECT id, tenant_id, app_id, kind, trigger, created_at FROM core.jobs
        WHERE status = 'queued' AND {ExplorerKinds} AND created_at <= $1 ORDER BY created_at LIMIT $2
        """;

    internal const string StaleSql = $"""
        SELECT id, tenant_id FROM core.jobs WHERE status = 'running' AND {ExplorerKinds} AND updated_at <= $1
        ORDER BY updated_at LIMIT $2
        """;

    internal const string ExpiredQueuedSql = $"""
        SELECT id, tenant_id FROM core.jobs WHERE status = 'queued' AND {ExplorerKinds} AND created_at <= $1
        ORDER BY created_at LIMIT $2
        """;

    public async Task<string?> RegionOfAsync(Guid tenantId, CancellationToken ct)
    {
        await using var command = ops.CreateCommand(RegionSql);
        command.Parameters.Add(new NpgsqlParameter { Value = tenantId });
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
    }

    /// <summary>queued -> running once a worker took the job; false when it was no longer queued.</summary>
    public async Task<bool> MarkDispatchedAsync(Guid jobId, DateTimeOffset now, CancellationToken ct)
    {
        await using var command = ops.CreateCommand(MarkDispatchedSql);
        command.Parameters.Add(new NpgsqlParameter { Value = jobId });
        command.Parameters.Add(new NpgsqlParameter { Value = now });
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    public async Task<IReadOnlyList<Job>> QueuedAsync(DateTimeOffset createdBefore, int limit, CancellationToken ct)
    {
        await using var command = ops.CreateCommand(QueuedSql);
        command.Parameters.Add(new NpgsqlParameter { Value = createdBefore });
        command.Parameters.Add(new NpgsqlParameter { Value = limit });
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var jobs = new List<Job>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            jobs.Add(new Job
            {
                Id = reader.GetGuid(0), TenantId = reader.GetGuid(1), AppId = reader.GetGuid(2), Kind = reader.GetString(3),
                Trigger = reader.GetString(4), CreatedAt = reader.GetFieldValue<DateTimeOffset>(5),
            });
        }

        return jobs;
    }

    /// <summary>Running explorer jobs with no report since <paramref name="updatedBefore"/> (the worker died).</summary>
    public Task<IReadOnlyList<(Guid JobId, Guid TenantId)>> StaleRunningAsync(DateTimeOffset updatedBefore, int limit,
        CancellationToken ct) => IdsAsync(StaleSql, updatedBefore, limit, ct);

    /// <summary>Explorer jobs still queued since before <paramref name="createdBefore"/> (no explore worker took them).</summary>
    public Task<IReadOnlyList<(Guid JobId, Guid TenantId)>> ExpiredQueuedAsync(DateTimeOffset createdBefore, int limit,
        CancellationToken ct) => IdsAsync(ExpiredQueuedSql, createdBefore, limit, ct);

    private async Task<IReadOnlyList<(Guid JobId, Guid TenantId)>> IdsAsync(string sql, DateTimeOffset before, int limit,
        CancellationToken ct)
    {
        await using var command = ops.CreateCommand(sql);
        command.Parameters.Add(new NpgsqlParameter { Value = before });
        command.Parameters.Add(new NpgsqlParameter { Value = limit });
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var jobs = new List<(Guid, Guid)>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            jobs.Add((reader.GetGuid(0), reader.GetGuid(1)));
        }

        return jobs;
    }
}
