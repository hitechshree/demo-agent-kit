using DemoAgent.Core.Api.Data;
using NpgsqlTypes;

namespace DemoAgent.Core.Api.Retention;

/// <summary>
/// <see cref="IRetentionStore"/> on the demoagent_ops connection (BYPASSRLS, like partition maintenance). Every
/// statement names the tenant explicitly. The delete is one statement (data-modifying CTEs), so the brief, events,
/// session rows and the audit entry are removed and written atomically; foreign keys are checked at statement end.
/// </summary>
public sealed class PostgresRetentionStore(OpsDataSource ops) : IRetentionStore
{
    public async Task<IReadOnlyList<TenantRetention>> ListTenantsAsync(CancellationToken ct)
    {
        var command = ops.CreateCommand("SELECT id, data_retention_days FROM core.tenants ORDER BY id");
        await using (command.ConfigureAwait(false))
        {
            var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                var result = new List<TenantRetention>();
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    result.Add(new TenantRetention(reader.GetGuid(0), reader.GetInt32(1)));
                }

                return result;
            }
        }
    }

    public async Task<IReadOnlyList<ExpiredSession>> ListExpiredSessionsAsync(Guid tenantId, DateTimeOffset cutoff, int limit,
        CancellationToken ct)
    {
        var command = ops.CreateCommand("""
            SELECT id, recording_ref, transcript_ref, action_log_ref FROM core.sessions
            WHERE tenant_id = @tenant AND requested_at < @cutoff
            ORDER BY requested_at, id LIMIT @limit
            """);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue("tenant", tenantId);
            command.Parameters.AddWithValue("cutoff", cutoff.ToUniversalTime());
            command.Parameters.AddWithValue("limit", limit);
            var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                var result = new List<ExpiredSession>();
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var refs = Enumerable.Range(1, 3).Where(i => !reader.IsDBNull(i)).Select(reader.GetString).ToList();
                    result.Add(new ExpiredSession(reader.GetGuid(0), refs));
                }

                return result;
            }
        }
    }

    public async Task<int> DeleteSessionsAsync(Guid tenantId, IReadOnlyList<Guid> sessionIds, int artefacts, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sessionIds);
        if (sessionIds.Count == 0)
        {
            return 0;
        }

        var command = ops.CreateCommand("""
            WITH ids AS (SELECT id FROM core.sessions WHERE tenant_id = @tenant AND id = ANY(@ids)),
            b AS (DELETE FROM core.briefs WHERE tenant_id = @tenant AND session_id IN (SELECT id FROM ids)),
            e AS (DELETE FROM core.session_events WHERE tenant_id = @tenant AND session_id IN (SELECT id FROM ids)),
            s AS (DELETE FROM core.sessions WHERE tenant_id = @tenant AND id IN (SELECT id FROM ids) RETURNING id)
            INSERT INTO core.audit_log (id, tenant_id, action, entity_type, after)
            SELECT @audit, @tenant, 'retention.purged', 'session',
                   jsonb_build_object('sessions', (SELECT count(*) FROM s), 'artefacts', @artefacts)
            RETURNING (after->>'sessions')::int
            """);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue("tenant", tenantId);
            command.Parameters.AddWithValue("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, sessionIds.ToArray());
            command.Parameters.AddWithValue("audit", Guid.CreateVersion7());
            command.Parameters.AddWithValue("artefacts", artefacts);
            return (int)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0);
        }
    }
}
