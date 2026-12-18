using System.Text.Json;
using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Auth;
using DemoAgent.Core.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Endpoints;

/// <summary>A visitor with their latest brief (03-api.md 4.5).</summary>
internal sealed record Lead(
    Guid VisitorId, string? Name, string? Email, string? Company, string? Role, DateTimeOffset FirstSeenAt,
    DateTimeOffset LastSeenAt, int SessionsCount, Guid? LatestSessionId, string? LeadScore, string? NextStep,
    DateTimeOffset? BriefAt, string? CrmSyncStatus);

/// <summary>
/// GET /v1/leads?score=&amp;from=&amp;to=&amp;q=&amp;limit= (viewer+): visitors seen in the window, newest first, with
/// their session count and latest brief. <c>score</c> filters on the latest brief's lead score. No cursor yet: the
/// newest <c>limit</c> (max 200) visitors are returned.
/// </summary>
internal static class LeadEndpoints
{
    public const int DefaultLimit = 100;
    public const int MaxLimit = 200;
    private static readonly string[] Scores = ["hot", "warm", "cold"];

    public static RouteGroupBuilder MapLeads(this RouteGroupBuilder v1)
    {
        v1.MapGet("/leads", ListAsync).WithTags("Leads").RequireAuthorization(Roles.Viewer);
        return v1;
    }

    private static async Task<IResult> ListAsync(DemoAgentDb db, string? score, DateTimeOffset? from, DateTimeOffset? to,
        string? q, int? limit, CancellationToken ct)
    {
        var size = limit ?? DefaultLimit;
        if (size is < 1 or > MaxLimit)
        {
            throw ApiException.Validation("limit", $"limit must be 1-{MaxLimit}.");
        }

        if (score is not null && !Scores.Contains(score))
        {
            throw ApiException.Validation("score", "score must be hot, warm or cold.");
        }

        var visitors = db.Visitors.AsNoTracking();
        visitors = from is null ? visitors : visitors.Where(v => v.LastSeenAt >= from);
        visitors = to is null ? visitors : visitors.Where(v => v.LastSeenAt < to);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var pattern = "%" + q.Trim().Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal)
                .Replace("_", "\\_", StringComparison.Ordinal) + "%";
            visitors = visitors.Where(v => EF.Functions.ILike(v.Name ?? "", pattern)
                || EF.Functions.ILike(v.Email ?? "", pattern) || EF.Functions.ILike(v.Company ?? "", pattern));
        }

        if (score is not null)
        {
            // Latest brief per visitor has this score.
            visitors = visitors.Where(v => db.Briefs
                .Join(db.Sessions, b => b.SessionId, s => s.Id, (b, s) => new { b, s })
                .Where(x => x.s.VisitorId == v.Id).OrderByDescending(x => x.b.CreatedAt)
                .Select(x => x.b.LeadScore).FirstOrDefault() == score);
        }

        var rows = await visitors.OrderByDescending(v => v.LastSeenAt).ThenByDescending(v => v.Id).Take(size)
            .ToListAsync(ct).ConfigureAwait(false);
        var ids = rows.Select(v => v.Id).ToList();
        var sessions = await db.Sessions.AsNoTracking().Where(s => s.VisitorId != null && ids.Contains(s.VisitorId.Value))
            .Select(s => new { s.Id, s.VisitorId, s.RequestedAt }).ToListAsync(ct).ConfigureAwait(false);
        var sessionIds = sessions.Select(s => s.Id).ToList();
        var briefs = await db.Briefs.AsNoTracking().Where(b => sessionIds.Contains(b.SessionId))
            .ToListAsync(ct).ConfigureAwait(false);
        var visitorOf = sessions.ToDictionary(s => s.Id, s => s.VisitorId);

        var leads = rows.Select(v =>
        {
            var own = sessions.Where(s => s.VisitorId == v.Id).ToList();
            var brief = briefs.Where(b => visitorOf.GetValueOrDefault(b.SessionId) == v.Id)
                .OrderByDescending(b => b.CreatedAt).FirstOrDefault();
            var latestSession = brief?.SessionId ?? own.OrderByDescending(s => s.RequestedAt).FirstOrDefault()?.Id;
            return new Lead(v.Id, v.Name, v.Email, v.Company, v.Role, v.FirstSeenAt, v.LastSeenAt, own.Count, latestSession,
                brief?.LeadScore, brief is null ? null : NextStep(brief.Body), brief?.CreatedAt, brief?.CrmSyncStatus);
        }).ToList();
        return Results.Ok(leads);
    }

    private static string? NextStep(JsonDocument body) =>
        body.RootElement.ValueKind == JsonValueKind.Object
        && body.RootElement.TryGetProperty("next_step", out var step) && step.ValueKind == JsonValueKind.String
            ? step.GetString()
            : null;
}
