using Npgsql;

namespace DemoAgent.Integrations.Data;

/// <summary>
/// The two cross-tenant queries (ops role; reviewed like the Orchestrator's, 02-database.md section 2). They read and
/// write only ids, hashes and lease times; content is always read under the returned tenant.
/// </summary>
public sealed class PostgresOpsQueries(NpgsqlDataSource opsDataSource) : IOpsQueries
{
    public async Task<ConsumedOAuthState?> ConsumeOAuthStateAsync(string type, string stateHash, CancellationToken ct)
    {
        await using var connection = await opsDataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            DELETE FROM core.oauth_states WHERE type = $1 AND state_hash = $2
            RETURNING tenant_id, code_verifier, created_by, expires_at > now()
            """, connection);
        cmd.Parameters.Add(new NpgsqlParameter { Value = type });
        cmd.Parameters.Add(new NpgsqlParameter { Value = stateHash });
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false) || !reader.GetBoolean(3))
        {
            return null;
        }

        return new ConsumedOAuthState(reader.GetGuid(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetGuid(2));
    }

    public async Task<IReadOnlyList<ClaimedDelivery>> ClaimDueWebhooksAsync(int limit, TimeSpan lease, CancellationToken ct)
    {
        await using var connection = await opsDataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            UPDATE core.integration_deliveries d SET locked_until = now() + make_interval(secs => $2)
            WHERE d.id IN (
              SELECT id FROM core.integration_deliveries
              WHERE status = 'pending' AND kind = 'webhook' AND next_attempt_at <= now()
                AND (locked_until IS NULL OR locked_until < now())
              ORDER BY next_attempt_at
              LIMIT $1
              FOR UPDATE SKIP LOCKED)
            RETURNING d.tenant_id, d.id
            """, connection);
        cmd.Parameters.Add(new NpgsqlParameter { Value = limit });
        cmd.Parameters.Add(new NpgsqlParameter { Value = lease.TotalSeconds });
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var claimed = new List<ClaimedDelivery>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            claimed.Add(new ClaimedDelivery(reader.GetGuid(0), reader.GetGuid(1)));
        }

        return claimed;
    }
}
