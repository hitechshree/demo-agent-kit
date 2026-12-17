using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Auth;
using DemoAgent.Core.Api.Data;
using DemoAgent.Shared.Http;
using DemoAgent.Shared.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Endpoints;

/// <summary>
/// <c>PUT /internal/v1/worker/meeting/participants</c>: the meeting worker reports who is in the call and their talk
/// time (task 2.3, ADR 0038), upserted into <c>meetings.participants</c> under RLS for the token's tenant and session
/// (hard rule 7; ADR 0035 reads them for the brief). Talk time only grows and <c>first_seen_at</c> only moves earlier,
/// so a late or repeated report cannot lose data. Emails are stored, never logged.
/// </summary>
internal static class WorkerMeetingEndpoints
{
    public const string ParticipantsPath = "/internal/v1/worker/meeting/participants";
    public const int MaxParticipants = 200;
    private const int MaxTalkTimeS = 86_400;
    private static readonly string[] ActiveStatuses = ["requested", "assigned", "live", "ending"];

    public static void MapWorkerMeetingEndpoints(this IEndpointRouteBuilder app) =>
        app.MapPut(ParticipantsPath, PutParticipantsAsync).RequireAuthorization(WorkerAuth.Policy).ExcludeFromDescription();

    private static async Task<IResult> PutParticipantsAsync(WorkerParticipantsUpdate body, HttpContext http,
        TenantContext tenant, DemoAgentDb db, CancellationToken ct)
    {
        (Guid sessionId, Guid tenantId) = WorkerAuth.Claims(http.User)
            ?? throw new ApiException(ErrorCodes.Unauthorized, 401, "Unauthorized", "The worker token names no session.");
        var rows = Validate(body);
        tenant.Set(tenantId);
        var session = await db.Sessions.AsNoTracking().Where(s => s.Id == sessionId)
            .Select(s => new { s.Channel, s.Status }).SingleOrDefaultAsync(ct).ConfigureAwait(false)
            ?? throw ApiException.NotFound("Session");
        if (session.Channel != "meeting")
        {
            throw ApiException.Conflict("The session is not a meeting.");
        }

        if (!ActiveStatuses.Contains(session.Status))
        {
            throw ApiException.Conflict("The session has ended.");
        }

        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (tx.ConfigureAwait(false))
            {
                foreach (var p in rows)
                {
                    await UpsertAsync(db, tenantId, sessionId, p, ct).ConfigureAwait(false);
                }

                await tx.CommitAsync(ct).ConfigureAwait(false);
            }
        }).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static Task<int> UpsertAsync(DemoAgentDb db, Guid tenantId, Guid sessionId, WorkerParticipant p,
        CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO meetings.participants
              (id, tenant_id, session_id, provider_participant_id, display_name, email, is_host, first_seen_at, talk_time_s)
            VALUES ({Guid.CreateVersion7()}, {tenantId}, {sessionId}, {p.ProviderParticipantId}, {p.DisplayName},
                    {p.Email}::citext, {p.IsHost}, {p.FirstSeenAt.ToUniversalTime()}, {p.TalkTimeS})
            ON CONFLICT (session_id, provider_participant_id) DO UPDATE SET
              display_name = EXCLUDED.display_name,
              email = COALESCE(EXCLUDED.email, participants.email),
              is_host = participants.is_host OR EXCLUDED.is_host,
              first_seen_at = LEAST(participants.first_seen_at, EXCLUDED.first_seen_at),
              talk_time_s = GREATEST(participants.talk_time_s, EXCLUDED.talk_time_s)
            """, ct);

    internal static IReadOnlyList<WorkerParticipant> Validate(WorkerParticipantsUpdate? body)
    {
        var list = body?.Participants ?? throw ApiException.Validation("participants", "participants is required.");
        if (list.Count > MaxParticipants)
        {
            throw ApiException.Validation("participants", $"At most {MaxParticipants} participants.");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var rows = new List<WorkerParticipant>(list.Count);
        foreach (var p in list)
        {
            if (p is null || string.IsNullOrWhiteSpace(p.ProviderParticipantId) || p.ProviderParticipantId.Length > 200)
            {
                throw ApiException.Validation("participants.provider_participant_id", "1-200 characters required.");
            }

            if (string.IsNullOrWhiteSpace(p.DisplayName) || p.DisplayName.Length > 200)
            {
                throw ApiException.Validation("participants.display_name", "1-200 characters required.");
            }

            if (p.TalkTimeS is < 0 or > MaxTalkTimeS)
            {
                throw ApiException.Validation("participants.talk_time_s", $"0-{MaxTalkTimeS} required.");
            }

            if (!seen.Add(p.ProviderParticipantId))
            {
                throw ApiException.Validation("participants.provider_participant_id", "Duplicate participant.");
            }

            rows.Add(p with { DisplayName = p.DisplayName.Trim(), Email = CleanEmail(p.Email) });
        }

        return rows;
    }

    /// <summary>A plausible address or null: provider data is untrusted and the column is optional.</summary>
    internal static string? CleanEmail(string? email)
    {
        var value = email?.Trim();
        return !string.IsNullOrEmpty(value) && value.Length <= 320 && System.Net.Mail.MailAddress.TryCreate(value, out var parsed)
            && string.Equals(parsed.Address, value, StringComparison.OrdinalIgnoreCase)
            ? value
            : null;
    }
}
