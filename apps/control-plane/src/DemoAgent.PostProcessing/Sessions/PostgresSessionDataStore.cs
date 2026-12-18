using System.Text.Json;
using DemoAgent.PostProcessing.Meetings;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Data;
using DemoAgent.Shared.Messaging;
using Npgsql;
using NpgsqlTypes;

namespace DemoAgent.PostProcessing.Sessions;

/// <summary>
/// Plain parameterized SQL as the app role. Each call opens a transaction and sets <c>app.tenant_id</c> for it, so
/// row-level security limits every statement to the message's tenant: a message naming another tenant's session
/// finds nothing (ADR 0019).
/// </summary>
public sealed class PostgresSessionDataStore(NpgsqlDataSource dataSource) : ISessionDataStore
{
    public const int MaxEvents = 20_000;
    private const int MaxEmailRecipients = 20;

    public async Task<SessionContext?> LoadAsync(Guid tenantId, Guid sessionId, CancellationToken ct)
    {
        await using var scope = await TenantScope.OpenAsync(dataSource, tenantId, ct).ConfigureAwait(false);
        SessionContext? session;
        await using (var cmd = scope.Command("""
            SELECT s.channel, s.language, s.duration_s, s.transcript_ref, s.recording_ref,
                   t.name, a.name, p.name, p.qualification_fields::text,
                   v.id, v.name, v.email::text, v.company, v.role, s.status, s.worker_id IS NOT NULL
            FROM core.sessions s
            JOIN core.tenants t ON t.id = s.tenant_id
            JOIN core.target_apps a ON a.id = s.app_id AND a.tenant_id = s.tenant_id
            JOIN core.personas p ON p.id = s.persona_id AND p.tenant_id = s.tenant_id
            LEFT JOIN core.visitors v ON v.id = s.visitor_id AND v.tenant_id = s.tenant_id
            WHERE s.id = $1 AND s.tenant_id = $2
            """, sessionId, tenantId))
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                return null;
            }

            var visitor = reader.IsDBNull(9) ? null : new VisitorInfo(reader.GetGuid(9), Str(reader, 10), Str(reader, 11),
                Str(reader, 12), Str(reader, 13));
            session = new SessionContext(sessionId, tenantId, reader.GetString(5), reader.GetString(6), reader.GetString(7),
                QualificationFields(reader.GetString(8)), visitor, reader.GetString(0), reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetInt32(2), Str(reader, 3), Str(reader, 4), [], reader.GetString(14),
                reader.GetBoolean(15));
        }

        var events = await EventsAsync(scope, sessionId, ct).ConfigureAwait(false);
        var meeting = session.IsMeeting ? await MeetingAsync(scope, sessionId, ct).ConfigureAwait(false) : null;
        await scope.CommitAsync(ct).ConfigureAwait(false);
        return session with { Events = events, Meeting = meeting };
    }

    public async Task<StoredBrief?> FindBriefAsync(Guid tenantId, Guid sessionId, CancellationToken ct)
    {
        await using var scope = await TenantScope.OpenAsync(dataSource, tenantId, ct).ConfigureAwait(false);
        await using var cmd = scope.Command(
            "SELECT id, body::text, lead_score, model, prompt_version FROM core.briefs WHERE session_id = $1", sessionId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        var score = JsonSerializer.Deserialize<LeadScore>(JsonSerializer.Serialize(reader.GetString(2)), MessageJson.Options);
        return new StoredBrief(reader.GetGuid(0), sessionId, reader.GetString(1), score, reader.GetString(3), reader.GetString(4));
    }

    public async Task<bool> InsertBriefAsync(Guid tenantId, StoredBrief brief, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(brief);
        await using var scope = await TenantScope.OpenAsync(dataSource, tenantId, ct).ConfigureAwait(false);
        await using var cmd = scope.Command("""
            INSERT INTO core.briefs (id, tenant_id, session_id, body, lead_score, model, prompt_version)
            VALUES ($1, $2, $3, $4, $5, $6, $7)
            ON CONFLICT (session_id) DO NOTHING
            """, brief.BriefId, tenantId, brief.SessionId, new NpgsqlParameter { Value = brief.BodyJson, NpgsqlDbType = NpgsqlDbType.Jsonb },
            ContractEnums.Wire(brief.LeadScore), brief.Model, brief.PromptVersion);
        var inserted = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
        await scope.CommitAsync(ct).ConfigureAwait(false);
        return inserted;
    }

    public async Task<DeliveryTargets> DeliveryTargetsAsync(Guid tenantId, CancellationToken ct)
    {
        await using var scope = await TenantScope.OpenAsync(dataSource, tenantId, ct).ConfigureAwait(false);
        await using var cmd = scope.Command(
            "SELECT type, config::text, secret_ref FROM core.integrations WHERE status = 'connected' ORDER BY created_at, id");
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var emails = new List<string>();
        var slack = new List<string>();
        var crm = new List<Crm_targets>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var type = reader.GetString(0);
            switch (type)
            {
                case "email":
                    emails.AddRange(EmailRecipients(reader.GetString(1)));
                    break;
                case "slack" when !reader.IsDBNull(2):
                    slack.Add(reader.GetString(2));
                    break;
                default:
                    if (CrmTarget(type) is { } target)
                    {
                        crm.Add(target);
                    }

                    break;
            }
        }

        return new DeliveryTargets([.. emails.Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxEmailRecipients)],
            [.. slack.Distinct(StringComparer.Ordinal)], [.. crm.Distinct()]);
    }

    /// <summary>The session's latest meeting bot and its participants (ADR 0035); <see cref="MeetingFacts.None"/> without a bot.</summary>
    private static async Task<MeetingFacts> MeetingAsync(TenantScope scope, Guid sessionId, CancellationToken ct)
    {
        var facts = MeetingFacts.None;
        await using (var cmd = scope.Command("""
            SELECT platform, bot_name, status, leave_reason, admitted_at, left_at FROM meetings.meeting_bots
            WHERE session_id = $1 ORDER BY created_at DESC, id DESC LIMIT 1
            """, sessionId))
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                facts = new MeetingFacts(reader.GetString(0), reader.GetString(1), reader.GetString(2), Str(reader, 3),
                    reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4),
                    reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5), []);
            }
        }

        await using var people = scope.Command($"""
            SELECT provider_participant_id, display_name, email::text, is_host, talk_time_s FROM meetings.participants
            WHERE session_id = $1 ORDER BY first_seen_at, id LIMIT {ParticipantStats.MaxParticipants * 2}
            """, sessionId);
        await using var rows = await people.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var participants = new List<MeetingParticipantRow>();
        while (await rows.ReadAsync(ct).ConfigureAwait(false))
        {
            participants.Add(new MeetingParticipantRow(Str(rows, 0), rows.GetString(1), Str(rows, 2), rows.GetBoolean(3), rows.GetInt32(4)));
        }

        return facts with { Participants = participants };
    }

    private static async Task<IReadOnlyList<StoredEvent>> EventsAsync(TenantScope scope, Guid sessionId, CancellationToken ct)
    {
        await using var cmd = scope.Command($"""
            SELECT ts, turn_id, type, actor, payload::text FROM core.session_events
            WHERE session_id = $1 ORDER BY ts, id LIMIT {MaxEvents}
            """, sessionId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var events = new List<StoredEvent>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            using var payload = JsonDocument.Parse(reader.GetString(4));
            events.Add(new StoredEvent(reader.GetFieldValue<DateTimeOffset>(0), Str(reader, 1), reader.GetString(2),
                reader.GetString(3), payload.RootElement.Clone()));
        }

        return events;
    }

    /// <summary>The persona's fields (<c>[{"key":"team_size","required":true}]</c>); malformed entries are skipped.</summary>
    internal static IReadOnlyList<QualificationField> QualificationFields(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return [.. doc.RootElement.EnumerateArray()
            .Where(f => f.ValueKind == JsonValueKind.Object && f.TryGetProperty("key", out var k) && k.ValueKind == JsonValueKind.String)
            .Select(f => new QualificationField(f.GetProperty("key").GetString()!,
                f.TryGetProperty("required", out var r) && r.ValueKind == JsonValueKind.True))];
    }

    /// <summary>An email integration's recipients (<c>{"to": ["sales@acme.com"]}</c>); invalid addresses are dropped.</summary>
    internal static IEnumerable<string> EmailRecipients(string configJson)
    {
        using var doc = JsonDocument.Parse(configJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("to", out var to)
            || to.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return [.. to.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!.Trim())
            .Where(IsAddress)];
    }

    private static bool IsAddress(string value) =>
        value.Length <= 254 && System.Net.Mail.MailAddress.TryCreate(value, out var address) && address.Address == value
        && address.DisplayName.Length == 0;

    private static Crm_targets? CrmTarget(string type) => type switch
    {
        "hubspot" => Crm_targets.Hubspot,
        "salesforce" => Crm_targets.Salesforce,
        "zoho" => Crm_targets.Zoho,
        "freshsales" => Crm_targets.Freshsales,
        _ => null,
    };

    private static string? Str(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    /// <summary>One connection and transaction with <c>app.tenant_id</c> set locally (fail closed without it).</summary>
    private sealed class TenantScope : IAsyncDisposable
    {
        private readonly NpgsqlConnection _connection;
        private readonly NpgsqlTransaction _transaction;

        private TenantScope(NpgsqlConnection connection, NpgsqlTransaction transaction)
        {
            _connection = connection;
            _transaction = transaction;
        }

        public static async Task<TenantScope> OpenAsync(NpgsqlDataSource dataSource, Guid tenantId, CancellationToken ct)
        {
            var connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
            try
            {
                var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
                var scope = new TenantScope(connection, transaction);
                await using var cmd = scope.Command(
                    $"SELECT set_config('{TenantConnectionInterceptor.SettingName}', $1, true)", tenantId.ToString("D"));
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                return scope;
            }
            catch
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        public NpgsqlCommand Command(string sql, params object[] parameters)
        {
            var cmd = new NpgsqlCommand(sql, _connection, _transaction);
            foreach (var p in parameters)
            {
                cmd.Parameters.Add(p as NpgsqlParameter ?? new NpgsqlParameter { Value = p });
            }

            return cmd;
        }

        public Task CommitAsync(CancellationToken ct) => _transaction.CommitAsync(ct);

        public async ValueTask DisposeAsync()
        {
            await _transaction.DisposeAsync().ConfigureAwait(false);
            await _connection.DisposeAsync().ConfigureAwait(false);
        }
    }
}
