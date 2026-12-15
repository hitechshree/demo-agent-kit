using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Messaging;
using Npgsql;
using NpgsqlTypes;

namespace DemoAgent.Orchestrator.Sessions;

/// <summary>
/// Plain SQL on <c>core.sessions</c> with the ops role (BYPASSRLS). Every statement names the session, its worker and,
/// where the message carries it, its tenant, and only moves a session forward from an open status, so a late,
/// repeated or foreign message changes nothing (handlers are idempotent).
/// </summary>
public sealed class PostgresSessionStore(NpgsqlDataSource dataSource, TimeProvider clock) : ISessionStore
{
    private const string OpenStatuses = "('requested','assigned','live','ending')";

    public async Task<bool> MarkLiveAsync(Guid sessionId, string workerId, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand("""
            UPDATE core.sessions SET status = 'live', started_at = COALESCE(started_at, $3)
            WHERE id = $1 AND worker_id = $2 AND status = 'assigned'
            """);
        cmd.Parameters.Add(new NpgsqlParameter { Value = sessionId });
        cmd.Parameters.Add(new NpgsqlParameter { Value = workerId });
        cmd.Parameters.Add(new NpgsqlParameter { Value = clock.GetUtcNow() });
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
    }

    public async Task<bool> CompleteAsync(SessionCompleted completed, string workerId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(completed);
        var tenant = completed.TenantId;
        await using var cmd = dataSource.CreateCommand($"""
            UPDATE core.sessions SET
              status = CASE WHEN $3 = 'worker_error' THEN 'failed' ELSE 'completed' END,
              end_reason = $3, ended_at = LEAST($4, now()),
              duration_s = $5, transcript_ref = $6, recording_ref = $7, action_log_ref = $8, usage = $9, cost_usd = $10
            WHERE id = $1 AND tenant_id = $2 AND worker_id = $11 AND status IN {OpenStatuses}
            """);
        cmd.Parameters.Add(new NpgsqlParameter { Value = completed.SessionId });
        cmd.Parameters.Add(new NpgsqlParameter { Value = tenant });
        cmd.Parameters.Add(new NpgsqlParameter { Value = ContractEnums.Wire(completed.EndReason) });
        cmd.Parameters.Add(new NpgsqlParameter { Value = completed.EndedAt.ToUniversalTime() });
        cmd.Parameters.Add(new NpgsqlParameter { Value = CompletionValues.DurationSeconds(completed.Usage) });
        cmd.Parameters.Add(Text(CompletionValues.TenantRef(completed.TranscriptRef, tenant)));
        cmd.Parameters.Add(Text(CompletionValues.TenantRef(completed.RecordingRef, tenant)));
        cmd.Parameters.Add(Text(CompletionValues.TenantRef(completed.ActionLogRef, tenant)));
        cmd.Parameters.Add(new NpgsqlParameter
        {
            Value = MessageJson.Serialize(CompletionValues.Bounded(completed.Usage)), NpgsqlDbType = NpgsqlDbType.Jsonb,
        });
        cmd.Parameters.Add(new NpgsqlParameter { Value = CompletionValues.CostUsd(completed.CostUsd) });
        cmd.Parameters.Add(new NpgsqlParameter { Value = workerId });
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
    }

    public async Task<bool> FailAsync(Guid sessionId, Guid tenantId, string workerId, string endReason, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand($"""
            UPDATE core.sessions SET status = 'failed', end_reason = $3, ended_at = $4,
              duration_s = CASE WHEN started_at IS NULL THEN NULL ELSE GREATEST(0, EXTRACT(EPOCH FROM ($4 - started_at))::int) END
            WHERE id = $1 AND tenant_id = $2 AND worker_id = $5 AND status IN {OpenStatuses}
            """);
        cmd.Parameters.Add(new NpgsqlParameter { Value = sessionId });
        cmd.Parameters.Add(new NpgsqlParameter { Value = tenantId });
        cmd.Parameters.Add(new NpgsqlParameter { Value = endReason });
        cmd.Parameters.Add(new NpgsqlParameter { Value = clock.GetUtcNow() });
        cmd.Parameters.Add(new NpgsqlParameter { Value = workerId });
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
    }

    private static NpgsqlParameter Text(string? value) =>
        new() { Value = (object?)value ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text };
}
