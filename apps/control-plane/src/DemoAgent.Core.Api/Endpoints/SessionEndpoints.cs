using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Auth;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Core.Api.Services;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Endpoints;

internal sealed record SessionVisitorInfo(Guid Id, string? Name, string? Email, string? Company);

internal sealed record SessionSummary(
    Guid Id, Guid AppId, string Channel, string Status, string Language, DateTimeOffset RequestedAt,
    DateTimeOffset? StartedAt, DateTimeOffset? EndedAt, string? EndReason, int? DurationS, string? LeadScore,
    SessionVisitorInfo? Visitor);

internal sealed record SessionLinks(Uri? Recording, Uri? Transcript, Uri? ActionLog);

internal sealed record SessionDetail(SessionSummary Session, JsonElement? Brief, SessionLinks Links);

internal sealed record SessionPage(IReadOnlyList<SessionSummary> Items, string? NextCursor);

internal sealed record SessionEventDto(
    Guid Id, string? TurnId, DateTimeOffset Ts, string Type, string Actor, JsonElement Payload, int? LatencyMs);

/// <summary><c>next_after</c> is an opaque cursor for <c>after=</c>; a plain timestamp is accepted there too.</summary>
internal sealed record SessionEventPage(IReadOnlyList<SessionEventDto> Items, string? NextAfter);

internal sealed record EndSessionRequest(string Reason);

internal sealed class EndSessionRequestValidator : AbstractValidator<EndSessionRequest>
{
    public EndSessionRequestValidator() => RuleFor(r => r.Reason).NotEmpty().MaximumLength(40).Matches("^[a-z_]+$");
}

/// <summary>Session reads, end and the live list with its SSE stream (03-api.md 4.1). Reads: viewer; end: admin.</summary>
internal static class SessionEndpoints
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 200;
    public const int MaxEvents = 1000;
    public static readonly TimeSpan LivePollInterval = TimeSpan.FromSeconds(2);

    private static readonly string[] OpenStatuses = ["requested", "assigned", "live"];

    public static RouteGroupBuilder MapSessions(this RouteGroupBuilder v1)
    {
        v1.MapCreateSession();
        var group = v1.MapGroup("/sessions").WithTags("Sessions");
        group.MapGet("", ListAsync).RequireAuthorization(Roles.Viewer);
        group.MapGet("/live", LiveAsync).RequireAuthorization(Roles.Viewer);
        group.MapGet("/live/stream", LiveStream).RequireAuthorization(Roles.Viewer);
        group.MapGet("/{id:guid}", GetAsync).RequireAuthorization(Roles.Viewer);
        group.MapGet("/{id:guid}/events", EventsAsync).RequireAuthorization(Roles.Viewer);
        group.MapPost("/{id:guid}/end", EndAsync).RequireAuthorization(Roles.Admin)
            .AddEndpointFilter<ValidationFilter<EndSessionRequest>>();
        return group;
    }

    private static async Task<IResult> ListAsync(DemoAgentDb db, DateTimeOffset? from, DateTimeOffset? to, string? channel,
        [Microsoft.AspNetCore.Mvc.FromQuery(Name = "lead_score")] string? leadScore, string? q, string? cursor, int? limit,
        CancellationToken ct)
    {
        var size = limit ?? DefaultPageSize;
        if (size is < 1 or > MaxPageSize)
        {
            throw ApiException.Validation("limit", $"limit must be 1-{MaxPageSize}.");
        }

        var query = Rows(db);
        query = from is null ? query : query.Where(s => s.RequestedAt >= from);
        query = to is null ? query : query.Where(s => s.RequestedAt < to);
        query = channel is null ? query : query.Where(s => s.Channel == channel);
        query = leadScore is null ? query : query.Where(s => s.LeadScore == leadScore);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var pattern = "%" + q.Trim().Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal)
                .Replace("_", "\\_", StringComparison.Ordinal) + "%";
            query = query.Where(s => EF.Functions.ILike(s.VisitorName ?? "", pattern)
                || EF.Functions.ILike(s.VisitorEmail ?? "", pattern) || EF.Functions.ILike(s.VisitorCompany ?? "", pattern));
        }

        if (cursor is not null)
        {
            var (at, id) = DecodeCursor(cursor);
            query = query.Where(s => s.RequestedAt < at || (s.RequestedAt == at && s.Id.CompareTo(id) < 0));
        }

        var rows = await query.OrderByDescending(s => s.RequestedAt).ThenByDescending(s => s.Id).Take(size + 1)
            .ToListAsync(ct).ConfigureAwait(false);
        var items = rows.Take(size).Select(ToSummary).ToList();
        var next = rows.Count > size ? EncodeCursor(items[^1]) : null;
        return Results.Ok(new SessionPage(items, next));
    }

    private static async Task<IResult> LiveAsync(DemoAgentDb db, CancellationToken ct) =>
        Results.Ok(await LiveSessionsAsync(db, ct).ConfigureAwait(false));

    private static Microsoft.AspNetCore.Http.HttpResults.ServerSentEventsResult<IReadOnlyList<SessionSummary>> LiveStream(DemoAgentDb db, CancellationToken ct) =>
        TypedResults.ServerSentEvents(PollLiveAsync(db, ct), eventType: "live");

    private static async Task<IResult> GetAsync(Guid id, DemoAgentDb db, CancellationToken ct)
    {
        var row = await Rows(db).FirstOrDefaultAsync(s => s.Id == id, ct).ConfigureAwait(false)
            ?? throw ApiException.NotFound("Session");
        var summary = ToSummary(row);
        var brief = await db.Briefs.AsNoTracking().Where(b => b.SessionId == id).Select(b => b.Body).FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        // Signed URLs need the object store adapter (task 1.5); until then no artefact is linked.
        return Results.Ok(new SessionDetail(summary, Json.ElOrNull(brief), new SessionLinks(null, null, null)));
    }

    private static async Task<IResult> EventsAsync(Guid id, DemoAgentDb db, string? after, int? limit, CancellationToken ct)
    {
        var size = limit ?? 500;
        if (size is < 1 or > MaxEvents)
        {
            throw ApiException.Validation("limit", $"limit must be 1-{MaxEvents}.");
        }

        if (!await db.Sessions.AnyAsync(s => s.Id == id, ct).ConfigureAwait(false))
        {
            throw ApiException.NotFound("Session");
        }

        var query = db.SessionEvents.AsNoTracking().Where(e => e.SessionId == id);
        if (!string.IsNullOrEmpty(after))
        {
            if (DateTimeOffset.TryParse(after, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var ts))
            {
                query = query.Where(e => e.Ts > ts);
            }
            else
            {
                // (ts, id) cursor: events sharing a timestamp across a page boundary are not skipped.
                var (at, lastId) = DecodeCursor(after, "after");
                query = query.Where(e => e.Ts > at || (e.Ts == at && e.Id.CompareTo(lastId) > 0));
            }
        }

        var events = await query.OrderBy(e => e.Ts).ThenBy(e => e.Id).Take(size).ToListAsync(ct).ConfigureAwait(false);
        var items = events.Select(e => new SessionEventDto(e.Id, e.TurnId, e.Ts, e.Type, e.Actor, Json.El(e.Payload), e.LatencyMs)).ToList();
        return Results.Ok(new SessionEventPage(items, items.Count == size ? EncodeCursor(items[^1].Ts, items[^1].Id) : null));
    }

    private static async Task<IResult> EndAsync(Guid id, EndSessionRequest body, HttpContext http, DemoAgentDb db,
        ISessionControl control, CancellationToken ct)
    {
        var session = await db.Sessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct).ConfigureAwait(false)
            ?? throw ApiException.NotFound("Session");
        if (!OpenStatuses.Contains(session.Status))
        {
            throw ApiException.Conflict($"The session is already {session.Status}.");
        }

        await control.EndAsync(session.TenantId, id, body.Reason, ct).ConfigureAwait(false);
        await db.Sessions.Where(s => s.Id == id && OpenStatuses.Contains(s.Status))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "ending"), ct).ConfigureAwait(false);
        await http.AuditAsync(db, session.TenantId, "session.end", "session", id, null, new { reason = body.Reason }, ct)
            .ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return Results.Accepted($"/v1/sessions/{id}");
    }

    private static async IAsyncEnumerable<IReadOnlyList<SessionSummary>> PollLiveAsync(DemoAgentDb db,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var timer = new PeriodicTimer(LivePollInterval);
        do
        {
            yield return await LiveSessionsAsync(db, ct).ConfigureAwait(false);
        }
        while (await NextTickAsync(timer, ct).ConfigureAwait(false));
    }

    private static async Task<bool> NextTickAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            return await timer.WaitForNextTickAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private static async Task<IReadOnlyList<SessionSummary>> LiveSessionsAsync(DemoAgentDb db, CancellationToken ct)
    {
        var rows = await Rows(db).Where(s => s.Status == "live").OrderBy(s => s.RequestedAt).Take(MaxPageSize)
            .ToListAsync(ct).ConfigureAwait(false);
        return rows.Select(ToSummary).ToList();
    }

    /// <summary>Flat session + visitor + brief rows; member-init so EF can filter and sort on any column.</summary>
    private static IQueryable<SessionRow> Rows(DemoAgentDb db) =>
        from s in db.Sessions.AsNoTracking()
        join v in db.Visitors on s.VisitorId equals v.Id into visitors
        from v in visitors.DefaultIfEmpty()
        join b in db.Briefs on s.Id equals b.SessionId into briefs
        from b in briefs.DefaultIfEmpty()
        select new SessionRow
        {
            Id = s.Id, AppId = s.AppId, Channel = s.Channel, Status = s.Status, Language = s.Language,
            RequestedAt = s.RequestedAt, StartedAt = s.StartedAt, EndedAt = s.EndedAt, EndReason = s.EndReason,
            DurationS = s.DurationS, LeadScore = b == null ? null : b.LeadScore, VisitorId = s.VisitorId,
            VisitorName = v == null ? null : v.Name, VisitorEmail = v == null ? null : v.Email,
            VisitorCompany = v == null ? null : v.Company,
        };

    private static SessionSummary ToSummary(SessionRow r) => new(r.Id, r.AppId, r.Channel, r.Status, r.Language,
        r.RequestedAt, r.StartedAt, r.EndedAt, r.EndReason, r.DurationS, r.LeadScore,
        r.VisitorId is { } visitorId ? new SessionVisitorInfo(visitorId, r.VisitorName, r.VisitorEmail, r.VisitorCompany) : null);

    private sealed class SessionRow
    {
        public Guid Id { get; init; }
        public Guid AppId { get; init; }
        public string Channel { get; init; } = "";
        public string Status { get; init; } = "";
        public string Language { get; init; } = "";
        public DateTimeOffset RequestedAt { get; init; }
        public DateTimeOffset? StartedAt { get; init; }
        public DateTimeOffset? EndedAt { get; init; }
        public string? EndReason { get; init; }
        public int? DurationS { get; init; }
        public string? LeadScore { get; init; }
        public Guid? VisitorId { get; init; }
        public string? VisitorName { get; init; }
        public string? VisitorEmail { get; init; }
        public string? VisitorCompany { get; init; }
    }

    private static string EncodeCursor(SessionSummary s) => EncodeCursor(s.RequestedAt, s.Id);

    private static string EncodeCursor(DateTimeOffset at, Guid id) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(at.UtcTicks.ToString(CultureInfo.InvariantCulture) + "|" + id.ToString("N")));

    private static (DateTimeOffset At, Guid Id) DecodeCursor(string cursor, string field = "cursor")
    {
        try
        {
            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(cursor)).Split('|');
            return (new DateTimeOffset(long.Parse(parts[0], CultureInfo.InvariantCulture), TimeSpan.Zero), Guid.ParseExact(parts[1], "N"));
        }
        catch (Exception ex) when (ex is FormatException or IndexOutOfRangeException or ArgumentOutOfRangeException
                                       or OverflowException)
        {
            throw ApiException.Validation(field, "Invalid cursor.");
        }
    }
}
