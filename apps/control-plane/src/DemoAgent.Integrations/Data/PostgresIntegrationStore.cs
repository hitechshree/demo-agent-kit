using System.Text.Json;
using System.Text.Json.Nodes;
using DemoAgent.Shared.Data;
using Npgsql;
using NpgsqlTypes;

namespace DemoAgent.Integrations.Data;

/// <summary>Plain parameterized SQL as the app role; each call is one transaction under its tenant (RLS).</summary>
public sealed class PostgresIntegrationStore(NpgsqlDataSource dataSource) : IIntegrationStore
{
    private const string IntegrationColumns = "id, tenant_id, type, config::text, secret_ref, status";
    private const string DeliveryColumns =
        "id, tenant_id, integration_id, kind, event_type, event_id, session_id, payload::text, status, attempts";

    public async Task<IReadOnlyList<IntegrationRecord>> ConnectedAsync(Guid tenantId, CancellationToken ct)
    {
        await using var scope = await TenantSqlScope.OpenAsync(dataSource, tenantId, ct).ConfigureAwait(false);
        await using var cmd = scope.Command(
            $"SELECT {IntegrationColumns} FROM core.integrations WHERE status = 'connected' ORDER BY created_at, id");
        var list = await ReadIntegrationsAsync(cmd, ct).ConfigureAwait(false);
        await scope.CommitAsync(ct).ConfigureAwait(false);
        return list;
    }

    public async Task<IntegrationRecord?> FindAsync(Guid tenantId, Guid integrationId, CancellationToken ct)
    {
        await using var scope = await TenantSqlScope.OpenAsync(dataSource, tenantId, ct).ConfigureAwait(false);
        await using var cmd = scope.Command($"SELECT {IntegrationColumns} FROM core.integrations WHERE id = $1", integrationId);
        var list = await ReadIntegrationsAsync(cmd, ct).ConfigureAwait(false);
        await scope.CommitAsync(ct).ConfigureAwait(false);
        return list.Count == 0 ? null : list[0];
    }

    public async Task<IntegrationRecord> UpsertCrmAsync(Guid tenantId, string type, JsonObject config, string secretRef,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        await using var scope = await TenantSqlScope.OpenAsync(dataSource, tenantId, ct).ConfigureAwait(false);
        IReadOnlyList<IntegrationRecord> updated;
        await using (var update = scope.Command($"""
            UPDATE core.integrations SET config = $2, secret_ref = $3, status = 'connected', last_error = NULL, updated_at = now()
            WHERE type = $1 AND status <> 'disconnected' RETURNING {IntegrationColumns}
            """, type, Jsonb(config.ToJsonString()), secretRef))
        {
            updated = await ReadIntegrationsAsync(update, ct).ConfigureAwait(false);
        }

        if (updated.Count == 0)
        {
            await using var insert = scope.Command($"""
                INSERT INTO core.integrations (id, tenant_id, type, config, secret_ref, status)
                VALUES ($1, $2, $3, $4, $5, 'connected') RETURNING {IntegrationColumns}
                """, Guid.CreateVersion7(), tenantId, type, Jsonb(config.ToJsonString()), secretRef);
            updated = await ReadIntegrationsAsync(insert, ct).ConfigureAwait(false);
        }

        await scope.CommitAsync(ct).ConfigureAwait(false);
        return updated[0];
    }

    public async Task UpdateIntegrationAsync(Guid tenantId, Guid integrationId, JsonObject config, string status, string? lastError,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        await using var scope = await TenantSqlScope.OpenAsync(dataSource, tenantId, ct).ConfigureAwait(false);
        await using var cmd = scope.Command("""
            UPDATE core.integrations SET config = $2, status = $3, last_error = $4, updated_at = now()
            WHERE id = $1 AND status <> 'disconnected'
            """, integrationId, Jsonb(config.ToJsonString()), status, DeliveryResult.Trim(lastError));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await scope.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task<LeadSource?> LeadAsync(Guid tenantId, Guid briefId, CancellationToken ct)
    {
        await using var scope = await TenantSqlScope.OpenAsync(dataSource, tenantId, ct).ConfigureAwait(false);
        await using var cmd = scope.Command("""
            SELECT b.id, b.session_id, v.email::text, v.name, v.company, v.role, b.lead_score, b.body::text
            FROM core.briefs b
            JOIN core.sessions s ON s.id = b.session_id AND s.tenant_id = b.tenant_id
            LEFT JOIN core.visitors v ON v.id = s.visitor_id AND v.tenant_id = s.tenant_id
            WHERE b.id = $1
            """, briefId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        var body = reader.GetString(7);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var buyer = root.TryGetProperty("buyer", out var b) && b.ValueKind == JsonValueKind.Object ? b : default;
        var lead = new LeadSource(reader.GetGuid(0), reader.GetGuid(1), Str(reader, 2),
            Str(reader, 3) ?? Text(buyer, "name"), Str(reader, 4) ?? Text(buyer, "company"), Str(reader, 5) ?? Text(buyer, "role"),
            reader.GetString(6), Text(root, "summary") ?? string.Empty, Text(root, "next_step"), body);
        return lead;
    }

    public async Task<(DeliveryRecord Delivery, bool Created)> StartDeliveryAsync(Guid tenantId, NewDelivery delivery,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        await using var scope = await TenantSqlScope.OpenAsync(dataSource, tenantId, ct).ConfigureAwait(false);
        DeliveryRecord? record;
        await using (var insert = scope.Command($"""
            INSERT INTO core.integration_deliveries
              (id, tenant_id, integration_id, kind, event_type, event_id, session_id, payload, next_attempt_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9)
            ON CONFLICT (integration_id, event_id) DO NOTHING
            RETURNING {DeliveryColumns}
            """, Guid.CreateVersion7(), tenantId, delivery.IntegrationId, delivery.Kind, delivery.EventType, delivery.EventId,
            delivery.SessionId, Jsonb(delivery.PayloadJson), delivery.NextAttemptAt))
        {
            record = await ReadDeliveryAsync(insert, ct).ConfigureAwait(false);
        }

        var created = record is not null;
        if (record is null)
        {
            await using var existing = scope.Command(
                $"SELECT {DeliveryColumns} FROM core.integration_deliveries WHERE integration_id = $1 AND event_id = $2",
                delivery.IntegrationId, delivery.EventId);
            record = await ReadDeliveryAsync(existing, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Delivery vanished between insert and read.");
        }

        await scope.CommitAsync(ct).ConfigureAwait(false);
        return (record, created);
    }

    public async Task<DeliveryRecord?> LoadDeliveryAsync(Guid tenantId, Guid deliveryId, CancellationToken ct)
    {
        await using var scope = await TenantSqlScope.OpenAsync(dataSource, tenantId, ct).ConfigureAwait(false);
        await using var cmd = scope.Command($"SELECT {DeliveryColumns} FROM core.integration_deliveries WHERE id = $1", deliveryId);
        var record = await ReadDeliveryAsync(cmd, ct).ConfigureAwait(false);
        await scope.CommitAsync(ct).ConfigureAwait(false);
        return record;
    }

    public async Task FinishAttemptAsync(Guid tenantId, Guid deliveryId, DeliveryResult result, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(result);
        var done = result.Status is DeliveryResult.Succeeded or DeliveryResult.Failed or DeliveryResult.Skipped;
        await using var scope = await TenantSqlScope.OpenAsync(dataSource, tenantId, ct).ConfigureAwait(false);
        await using var cmd = scope.Command("""
            UPDATE core.integration_deliveries
            SET status = $2, attempts = $3, next_attempt_at = $4, last_status_code = $5, last_error = $6,
                external_id = COALESCE($7, external_id), locked_until = NULL, updated_at = $8,
                completed_at = CASE WHEN $9 THEN $8 ELSE NULL END
            WHERE id = $1
            """, deliveryId, result.Status, result.Attempts, result.NextAttemptAt, result.StatusCode,
            DeliveryResult.Trim(result.Error), result.ExternalId, result.At, done);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await scope.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task SetBriefSyncAsync(Guid tenantId, Guid briefId, string status, JsonObject detail, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(detail);
        await using var scope = await TenantSqlScope.OpenAsync(dataSource, tenantId, ct).ConfigureAwait(false);
        await using var cmd = scope.Command("UPDATE core.briefs SET crm_sync_status = $2, crm_sync_detail = $3 WHERE id = $1",
            briefId, status, Jsonb(detail.ToJsonString()));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await scope.CommitAsync(ct).ConfigureAwait(false);
    }

    private static NpgsqlParameter Jsonb(string? json) =>
        new() { Value = (object?)json ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Jsonb };

    private static async Task<IReadOnlyList<IntegrationRecord>> ReadIntegrationsAsync(NpgsqlCommand cmd, CancellationToken ct)
    {
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var list = new List<IntegrationRecord>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var config = JsonNode.Parse(reader.GetString(3)) as JsonObject ?? [];
            list.Add(new IntegrationRecord(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), config, Str(reader, 4),
                reader.GetString(5)));
        }

        return list;
    }

    private static async Task<DeliveryRecord?> ReadDeliveryAsync(NpgsqlCommand cmd, CancellationToken ct)
    {
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        return new DeliveryRecord(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3), reader.GetString(4),
            reader.GetGuid(5), reader.IsDBNull(6) ? null : reader.GetGuid(6), Str(reader, 7), reader.GetString(8), reader.GetInt32(9));
    }

    private static string? Str(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
