using System.Text.Json;
using DemoAgent.Core.Api.Data;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Messaging;
using DemoAgent.Shared.Tenancy;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace DemoAgent.Core.Api.Messaging;

/// <summary>
/// SessionEventBatch (queue <c>session.events</c>, 01-contracts.md section 3.3) into <c>core.session_events</c>.
/// The batch is written under its own tenant (RLS), only for a session of that tenant that is open or ended less than
/// <see cref="LateGrace"/> ago (the final batch can arrive after SessionCompleted), only events of that session, and at
/// most <see cref="MaxEventsPerSession"/> per session. Redelivered batches are idempotent: event ids are kept,
/// duplicates are skipped. The broker publisher is trusted for the tenant/session pair (ADR 0015, HUMAN-TODO item 21).
/// Stored events also feed the session metrics (<see cref="SessionEventMetrics"/>, ADR 0022); a redelivered batch of
/// which some events were already stored is not counted again.
/// </summary>
public sealed partial class SessionEventBatchHandler(DemoAgentDb db, TenantContext tenant, SessionEventPartitions partitions,
    ILogger<SessionEventBatchHandler> logger, SessionEventMetrics? metrics = null) : IMessageHandler<SessionEventBatch>
{
    public const int MaxEventsPerSession = 20_000;
    public static readonly TimeSpan LateGrace = TimeSpan.FromMinutes(15);
    public const int MaxEvents = 200;
    public const int MaxPayloadBytes = 16 * 1024;
    private const int MaxTextLength = 200;
    private static readonly TimeSpan MaxClockSkew = TimeSpan.FromMinutes(10);
    private static readonly string[] OpenStatuses = ["requested", "assigned", "live", "ending"];

    public async Task HandleAsync(SessionEventBatch message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.TenantId == Guid.Empty || message.Events is not { Count: > 0 and <= MaxEvents } all)
        {
            LogRejected(message.SessionId, "empty or oversized batch");
            return;
        }

        tenant.Set(message.TenantId);
        var session = await db.Sessions.AsNoTracking().Where(s => s.Id == message.SessionId)
            .Select(s => new { s.Status, s.RequestedAt, s.EndedAt, s.AppId, s.Channel }).SingleOrDefaultAsync(ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        if (session is null)
        {
            LogRejected(message.SessionId, "unknown session");
            return;
        }

        if (!OpenStatuses.Contains(session.Status) && (session.EndedAt ?? session.RequestedAt) + LateGrace < now)
        {
            LogRejected(message.SessionId, "session finished");
            return;
        }

        var stored = await db.SessionEvents.CountAsync(e => e.SessionId == message.SessionId, ct).ConfigureAwait(false);
        if (stored >= MaxEventsPerSession)
        {
            LogRejected(message.SessionId, "event quota reached");
            return;
        }

        var events = all.Where(e => e is not null).Take(MaxEventsPerSession - stored).ToList();
        var rows = events.Where(e => Acceptable(e, message.SessionId, session.RequestedAt, now)).ToList();
        if (rows.Count < all.Count)
        {
            LogDropped(message.SessionId, all.Count - rows.Count);
        }

        if (rows.Count > 0)
        {
            var inserted = await InsertAsync(message.TenantId, message.SessionId, rows, ct).ConfigureAwait(false);
            if (inserted == rows.Count)
            {
                metrics?.Record(rows, message.TenantId, session.AppId, session.Channel);
            }
        }
    }

    private static bool Acceptable(SessionEvent e, Guid sessionId, DateTimeOffset requestedAt, DateTimeOffset now) =>
        e.SessionId == sessionId && e.EventId != Guid.Empty
        && e.Ts >= requestedAt - MaxClockSkew && e.Ts <= now + MaxClockSkew
        && e.Payload.ValueKind == JsonValueKind.Object && System.Text.Encoding.UTF8.GetByteCount(e.Payload.GetRawText()) <= MaxPayloadBytes
        && (e.TurnId?.Length ?? 0) <= MaxTextLength && (e.TraceId?.Length ?? 0) <= MaxTextLength
        && e.LatencyMs is null or (>= 0 and <= 3_600_000);

    private async Task<int> InsertAsync(Guid tenantId, Guid sessionId, List<SessionEvent> rows, CancellationToken ct)
    {
        const string Sql = """
            INSERT INTO core.session_events (id, tenant_id, session_id, turn_id, ts, type, actor, payload, latency_ms, trace_id)
            SELECT e.id, @tenant, @session, e.turn_id, e.ts, e.type, e.actor, e.payload::jsonb, e.latency_ms, e.trace_id
            FROM unnest(@ids, @turns, @ts, @types, @actors, @payloads, @latencies, @traces)
                 AS e(id, turn_id, ts, type, actor, payload, latency_ms, trace_id)
            ON CONFLICT DO NOTHING
            """;
        NpgsqlParameter[] parameters =
        [
            new("tenant", tenantId),
            new("session", sessionId),
            new("ids", rows.Select(e => e.EventId).ToArray()),
            new("turns", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = rows.Select(e => e.TurnId).ToArray() },
            new("ts", rows.Select(e => e.Ts.ToUniversalTime()).ToArray()),
            new("types", rows.Select(e => ContractEnums.Wire(e.Type)).ToArray()),
            new("actors", rows.Select(e => ContractEnums.Wire(e.Actor)).ToArray()),
            new("payloads", rows.Select(e => e.Payload.GetRawText()).ToArray()),
            new("latencies", NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = rows.Select(e => e.LatencyMs).ToArray() },
            new("traces", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = rows.Select(e => e.TraceId).ToArray() },
        ];
        int inserted;
        try
        {
            inserted = await db.Database.ExecuteSqlRawAsync(Sql, parameters, ct).ConfigureAwait(false);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.CheckViolation)
        {
            // "no partition of relation found": the maintenance job is behind. Create partitions and try once more.
            LogNoPartition(sessionId);
            await partitions.EnsureAsync(ct).ConfigureAwait(false);
            inserted = await db.Database.ExecuteSqlRawAsync(Sql, parameters.Select(Copy), ct).ConfigureAwait(false);
        }

        LogStored(sessionId, inserted, rows.Count);
        return inserted;
    }

    private static NpgsqlParameter Copy(NpgsqlParameter p) => p.Clone();

    [LoggerMessage(Level = LogLevel.Warning, Message = "No session_events partition for session {SessionId}; creating")]
    private partial void LogNoPartition(Guid sessionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Event batch for session {SessionId} rejected: {Reason}")]
    private partial void LogRejected(Guid sessionId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Dropped {Count} invalid events of session {SessionId}")]
    private partial void LogDropped(Guid sessionId, int count);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Stored {Inserted} of {Count} events for session {SessionId}")]
    private partial void LogStored(Guid sessionId, int inserted, int count);
}
