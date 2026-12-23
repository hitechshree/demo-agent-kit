using System.Text.Json;
using DemoAgent.Core.Api.Data;
using Npgsql;
using NpgsqlTypes;

namespace DemoAgent.Core.Api.Retention;

/// <summary>
/// <see cref="IRetentionStore"/> on the demoagent_ops connection (BYPASSRLS, like partition maintenance). Every
/// statement names the tenant explicitly. Deletes are single statements (data-modifying CTEs), so rows and their audit
/// entry are removed and written atomically; foreign keys are checked at statement end.
/// </summary>
public sealed class PostgresRetentionStore(OpsDataSource ops) : IRetentionStore
{
    public async Task<IReadOnlyList<TenantRetention>> ListTenantsAsync(CancellationToken ct)
    {
        var command = ops.CreateCommand("SELECT id, data_retention_days FROM core.tenants ORDER BY id");
        await using (command.ConfigureAwait(false))
        {
            return await ReadAllAsync(command, r => new TenantRetention(r.GetGuid(0), r.GetInt32(1)), ct).ConfigureAwait(false);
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
            return await ReadAllAsync(command, r => new ExpiredSession(r.GetGuid(0),
                Enumerable.Range(1, 3).Where(i => !r.IsDBNull(i)).Select(r.GetString).ToList()), ct).ConfigureAwait(false);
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
            -- Webhook payloads (brief.ready carries the brief) go with the briefs, as in the privacy delete (ADR 0026).
            d AS (DELETE FROM core.integration_deliveries WHERE tenant_id = @tenant AND session_id IN (SELECT id FROM ids)),
            b AS (DELETE FROM core.briefs WHERE tenant_id = @tenant AND session_id IN (SELECT id FROM ids)),
            e AS (DELETE FROM core.session_events WHERE tenant_id = @tenant AND session_id IN (SELECT id FROM ids)),
            p AS (DELETE FROM meetings.participants WHERE tenant_id = @tenant AND session_id IN (SELECT id FROM ids)),
            m AS (DELETE FROM meetings.meeting_bots WHERE tenant_id = @tenant AND session_id IN (SELECT id FROM ids)),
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

    public async Task<int> DeleteOrphanVisitorsAsync(Guid tenantId, DateTimeOffset cutoff, int limit, CancellationToken ct)
    {
        // The audit row is written only when something was deleted; the DELETE runs either way (CTEs always execute).
        var command = ops.CreateCommand("""
            WITH v AS (
              DELETE FROM core.visitors WHERE tenant_id = @tenant AND id IN (
                SELECT x.id FROM core.visitors x
                WHERE x.tenant_id = @tenant AND x.last_seen_at < @cutoff
                  AND NOT EXISTS (SELECT 1 FROM core.sessions s WHERE s.tenant_id = @tenant AND s.visitor_id = x.id)
                ORDER BY x.last_seen_at LIMIT @limit)
              RETURNING id),
            n AS (SELECT count(*)::int AS visitors FROM v)
            INSERT INTO core.audit_log (id, tenant_id, action, entity_type, after)
            SELECT @audit, @tenant, 'retention.visitors_purged', 'visitor', jsonb_build_object('visitors', n.visitors)
            FROM n WHERE n.visitors > 0
            RETURNING (after->>'visitors')::int
            """);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue("tenant", tenantId);
            command.Parameters.AddWithValue("cutoff", cutoff.ToUniversalTime());
            command.Parameters.AddWithValue("limit", limit);
            command.Parameters.AddWithValue("audit", Guid.CreateVersion7());
            return (int)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0);
        }
    }

    public async Task<IReadOnlySet<Guid>> ExistingSessionsAsync(Guid tenantId, IReadOnlyCollection<Guid> sessionIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sessionIds);
        if (sessionIds.Count == 0)
        {
            return new HashSet<Guid>();
        }

        var command = ops.CreateCommand("SELECT id FROM core.sessions WHERE tenant_id = @tenant AND id = ANY(@ids)");
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue("tenant", tenantId);
            command.Parameters.AddWithValue("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, sessionIds.ToArray());
            return (await ReadAllAsync(command, r => r.GetGuid(0), ct).ConfigureAwait(false)).ToHashSet();
        }
    }

    public async Task<int> DeleteExpiredOAuthStatesAsync(DateTimeOffset now, CancellationToken ct)
    {
        var command = ops.CreateCommand("DELETE FROM core.oauth_states WHERE expires_at < @now");
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue("now", now);
            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task AuditOrphanArtefactsAsync(Guid tenantId, int sessions, int artefacts, CancellationToken ct)
    {
        var command = ops.CreateCommand("""
            INSERT INTO core.audit_log (id, tenant_id, action, entity_type, after)
            VALUES (@audit, @tenant, 'retention.orphan_artefacts_purged', 'session', @after)
            """);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue("audit", Guid.CreateVersion7());
            command.Parameters.AddWithValue("tenant", tenantId);
            command.Parameters.AddWithValue("after", NpgsqlDbType.Jsonb,
                JsonSerializer.Serialize(new { sessions, artefacts }));
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task<int> PurgeMeetingUrlsAsync(DateTimeOffset leftBefore, CancellationToken ct)
    {
        var connection = await ops.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var tx = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (tx.ConfigureAwait(false))
            {
                var perTenant = await NullMeetingUrlsAsync(connection, tx, leftBefore, ct).ConfigureAwait(false);
                if (perTenant.Count > 0)
                {
                    await AuditMeetingUrlsAsync(connection, tx, perTenant, ct).ConfigureAwait(false);
                }

                await tx.CommitAsync(ct).ConfigureAwait(false);
                return perTenant.Sum(t => t.Count);
            }
        }
    }

    public async Task<IReadOnlyList<string>> DropSessionEventPartitionsAsync(DateTimeOffset olderThan, CancellationToken ct)
    {
        var command = ops.CreateCommand("SELECT core.drop_session_event_partitions(@older)");
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue("older", olderThan.ToUniversalTime());
            return await ReadAllAsync(command, r => r.GetString(0), ct).ConfigureAwait(false);
        }
    }

    private static async Task<List<(Guid Tenant, int Count)>> NullMeetingUrlsAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, DateTimeOffset leftBefore, CancellationToken ct)
    {
        var command = new NpgsqlCommand("""
            WITH u AS (
              UPDATE meetings.meeting_bots SET meeting_url_enc = NULL
              WHERE meeting_url_enc IS NOT NULL AND left_at <= @before
              RETURNING tenant_id)
            SELECT tenant_id, count(*)::int FROM u GROUP BY tenant_id
            """, connection, tx);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue("before", leftBefore.ToUniversalTime());
            return await ReadAllAsync(command, r => (r.GetGuid(0), r.GetInt32(1)), ct).ConfigureAwait(false);
        }
    }

    private static async Task AuditMeetingUrlsAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        List<(Guid Tenant, int Count)> perTenant, CancellationToken ct)
    {
        var command = new NpgsqlCommand("""
            INSERT INTO core.audit_log (id, tenant_id, action, entity_type, after)
            SELECT a.id, a.tenant, 'retention.meeting_urls_purged', 'meeting_bot', jsonb_build_object('meeting_urls', a.n)
            FROM unnest(@ids, @tenants, @counts) AS a(id, tenant, n)
            """, connection, tx);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid,
                perTenant.Select(_ => Guid.CreateVersion7()).ToArray());
            command.Parameters.AddWithValue("tenants", NpgsqlDbType.Array | NpgsqlDbType.Uuid, perTenant.Select(t => t.Tenant).ToArray());
            command.Parameters.AddWithValue("counts", NpgsqlDbType.Array | NpgsqlDbType.Integer, perTenant.Select(t => t.Count).ToArray());
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task<List<T>> ReadAllAsync<T>(NpgsqlCommand command, Func<NpgsqlDataReader, T> map, CancellationToken ct)
    {
        var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
        {
            var result = new List<T>();
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                result.Add(map(reader));
            }

            return result;
        }
    }
}
