using Npgsql;

namespace DemoAgent.Meetings.Data;

/// <summary>A bot and its tenant, found across tenants.</summary>
public readonly record struct TenantBot(Guid TenantId, Guid BotId);

/// <summary>
/// The only cross-tenant (BYPASSRLS) statements of the Meetings service (ADR 0024): resolve a provider webhook to its
/// bot and tenant, list due work for the sweeps, and delete meeting URLs 24 h after the bot left. Every other read and
/// write runs under RLS with the tenant set.
/// </summary>
public sealed class OpsStore(NpgsqlDataSource ops)
{
    public async Task<TenantBot?> FindByProviderBotAsync(string provider, string providerBotId, CancellationToken ct)
    {
        await using var cmd = ops.CreateCommand(
            "SELECT tenant_id, id FROM meetings.meeting_bots WHERE provider = $1 AND provider_bot_id = $2");
        cmd.Parameters.Add(new NpgsqlParameter { Value = provider });
        cmd.Parameters.Add(new NpgsqlParameter { Value = providerBotId });
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? new TenantBot(reader.GetGuid(0), reader.GetGuid(1)) : null;
    }

    /// <summary>Scheduled bots whose join time (minus the lead) has come.</summary>
    public Task<IReadOnlyList<TenantBot>> DueJoinsAsync(DateTimeOffset joinBefore, CancellationToken ct) => ListAsync("""
        SELECT tenant_id, id FROM meetings.meeting_bots
        WHERE status = 'scheduled' AND (scheduled_join_at IS NULL OR scheduled_join_at <= $1)
        ORDER BY scheduled_join_at NULLS FIRST LIMIT 100
        """, joinBefore, ct);

    /// <summary>Bots waiting in the lobby since before <paramref name="since"/>.</summary>
    public Task<IReadOnlyList<TenantBot>> WaitingSinceAsync(DateTimeOffset since, CancellationToken ct) => ListAsync("""
        SELECT tenant_id, id FROM meetings.meeting_bots
        WHERE status = 'waiting_room' AND status_changed_at <= $1
        ORDER BY status_changed_at LIMIT 100
        """, since, ct);

    /// <summary>Deletes stored meeting URLs of bots that left before <paramref name="leftBefore"/>; returns the count.</summary>
    public async Task<int> PurgeMeetingUrlsAsync(DateTimeOffset leftBefore, CancellationToken ct)
    {
        await using var cmd = ops.CreateCommand(
            "UPDATE meetings.meeting_bots SET meeting_url_enc = NULL WHERE meeting_url_enc IS NOT NULL AND left_at <= $1");
        cmd.Parameters.Add(new NpgsqlParameter { Value = leftBefore });
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<TenantBot>> ListAsync(string sql, DateTimeOffset at, CancellationToken ct)
    {
        await using var cmd = ops.CreateCommand(sql);
        cmd.Parameters.Add(new NpgsqlParameter { Value = at });
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var bots = new List<TenantBot>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            bots.Add(new TenantBot(reader.GetGuid(0), reader.GetGuid(1)));
        }

        return bots;
    }
}
