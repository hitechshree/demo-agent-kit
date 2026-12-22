using DemoAgent.PostProcessing.Sessions;
using DemoAgent.Shared.Metering;
using Npgsql;
using NpgsqlTypes;

namespace DemoAgent.PostProcessing.Metering;

/// <summary>
/// Plain parameterized SQL as the app role, each call in one transaction with <c>app.tenant_id</c> set, so row-level
/// security limits every statement to the message's tenant (ADR 0027). The session row is locked while it is metered,
/// so two deliveries of the same SessionCompleted cannot both add it.
/// </summary>
public sealed class PostgresUsageStore(NpgsqlDataSource dataSource) : IUsageStore
{
    public const int MaxRecipients = 20;

    public async Task<MeterResult> MeterAsync(Guid tenantId, Guid sessionId, CancellationToken ct)
    {
        await using var scope = await TenantScope.OpenAsync(dataSource, tenantId, ct).ConfigureAwait(false);
        string status;
        DateTimeOffset? endedAt;
        int? durationS;
        decimal cost;
        bool meeting;
        bool metered;
        await using (var cmd = scope.Command("""
            SELECT status, ended_at, duration_s, cost_usd, channel, metered_at IS NOT NULL
            FROM core.sessions WHERE id = $1 AND tenant_id = $2 FOR UPDATE
            """, sessionId, tenantId))
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                return MeterResult.NotFound;
            }

            status = reader.GetString(0);
            endedAt = reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1);
            durationS = reader.IsDBNull(2) ? null : reader.GetInt32(2);
            cost = reader.IsDBNull(3) ? 0m : reader.GetDecimal(3);
            meeting = reader.GetString(4) == "meeting";
            metered = reader.GetBoolean(5);
        }

        if (status is not ("completed" or "failed") || endedAt is not { } ended)
        {
            return MeterResult.NotEnded;
        }

        var month = UsageMath.MonthOf(ended);
        var minutes = UsageMath.BilledMinutes(durationS);
        if (!metered)
        {
            await AddAsync(scope, tenantId, sessionId, month, minutes, meeting, cost, ct).ConfigureAwait(false);
        }

        var usage = await ReadMonthAsync(scope, tenantId, month, ct).ConfigureAwait(false);
        await scope.CommitAsync(ct).ConfigureAwait(false);
        return new MeterResult(metered ? MeterOutcome.AlreadyMetered : MeterOutcome.Metered, minutes, usage);
    }

    public async Task<bool> ClaimAlertAsync(Guid tenantId, DateOnly month, UsageAlertLevel level, CancellationToken ct)
    {
        var column = AlertColumn(level);
        await using var scope = await TenantScope.OpenAsync(dataSource, tenantId, ct).ConfigureAwait(false);
        await using var cmd = scope.Command(
            $"UPDATE core.usage_monthly SET {column} = now() WHERE tenant_id = $1 AND month = $2 AND {column} IS NULL",
            tenantId, Date(month));
        var claimed = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
        await scope.CommitAsync(ct).ConfigureAwait(false);
        return claimed;
    }

    public async Task ReleaseAlertAsync(Guid tenantId, DateOnly month, UsageAlertLevel level, CancellationToken ct)
    {
        var column = AlertColumn(level);
        await using var scope = await TenantScope.OpenAsync(dataSource, tenantId, ct).ConfigureAwait(false);
        await using var cmd = scope.Command(
            $"UPDATE core.usage_monthly SET {column} = NULL WHERE tenant_id = $1 AND month = $2", tenantId, Date(month));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await scope.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> AlertRecipientsAsync(Guid tenantId, CancellationToken ct)
    {
        await using var scope = await TenantScope.OpenAsync(dataSource, tenantId, ct).ConfigureAwait(false);
        await using var cmd = scope.Command($"""
            SELECT email::text FROM core.users WHERE tenant_id = $1 AND role IN ('owner', 'admin')
            ORDER BY CASE role WHEN 'owner' THEN 0 ELSE 1 END, created_at, id LIMIT {MaxRecipients}
            """, tenantId);
        var recipients = new List<string>();
        await using (var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                recipients.Add(reader.GetString(0));
            }
        }

        await scope.CommitAsync(ct).ConfigureAwait(false);
        return recipients;
    }

    private static async Task AddAsync(TenantScope scope, Guid tenantId, Guid sessionId, DateOnly month, int minutes, bool meeting,
        decimal cost, CancellationToken ct)
    {
        await using (var mark = scope.Command("UPDATE core.sessions SET metered_at = now() WHERE id = $1 AND tenant_id = $2",
            sessionId, tenantId))
        {
            await mark.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using var upsert = scope.Command("""
            INSERT INTO core.usage_monthly AS u (tenant_id, month, minutes, sessions, meeting_minutes, cost_usd)
            VALUES ($1, $2, $3, 1, $4, $5)
            ON CONFLICT (tenant_id, month) DO UPDATE SET
              minutes = u.minutes + EXCLUDED.minutes, sessions = u.sessions + 1,
              meeting_minutes = u.meeting_minutes + EXCLUDED.meeting_minutes, cost_usd = u.cost_usd + EXCLUDED.cost_usd
            """, tenantId, Date(month), (decimal)minutes, meeting ? minutes : 0m, cost);
        await upsert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<UsageMonth?> ReadMonthAsync(TenantScope scope, Guid tenantId, DateOnly month, CancellationToken ct)
    {
        await using var cmd = scope.Command("""
            SELECT COALESCE(u.minutes, 0), t.plan, t.monthly_minutes_allowance, t.hard_stop_at_allowance, t.name,
                   u.alert_80_sent_at, u.alert_100_sent_at
            FROM core.tenants t
            LEFT JOIN core.usage_monthly u ON u.tenant_id = t.id AND u.month = $2
            WHERE t.id = $1
            """, tenantId, Date(month));
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        return new UsageMonth(month, reader.GetDecimal(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetInt32(2),
            reader.GetBoolean(3), reader.GetString(4), At(reader, 5), At(reader, 6));
    }

    private static DateTimeOffset? At(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetFieldValue<DateTimeOffset>(ordinal);

    private static NpgsqlParameter Date(DateOnly month) => new() { Value = month, NpgsqlDbType = NpgsqlDbType.Date };

    /// <summary>The column of a level; a fixed whitelist, never caller text, is interpolated into the SQL.</summary>
    private static string AlertColumn(UsageAlertLevel level) => level switch
    {
        UsageAlertLevel.Warning => "alert_80_sent_at",
        UsageAlertLevel.Reached => "alert_100_sent_at",
        _ => throw new ArgumentOutOfRangeException(nameof(level), level, "Only warning and reached have alerts."),
    };
}
