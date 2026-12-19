using System.Globalization;
using System.Text;
using System.Text.Json;
using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Auth;
using DemoAgent.Core.Api.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Endpoints;

internal sealed record AuditActor(Guid Id, string Email, string DisplayName);

internal sealed record AuditEntryDto(
    Guid Id, DateTimeOffset At, string Action, string EntityType, Guid? EntityId, AuditActor? Actor,
    JsonElement? Before, JsonElement? After);

internal sealed record AuditPage(IReadOnlyList<AuditEntryDto> Items, string? NextCursor);

/// <summary>
/// GET /v1/audit-log (admin+): who changed what and when, newest first, with before/after (ADR 0033). The table is
/// append-only and RLS-scoped (migration 0001); this endpoint only reads it.
/// </summary>
internal static class AuditLogEndpoints
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 200;

    public static RouteGroupBuilder MapAuditLog(this RouteGroupBuilder v1)
    {
        v1.MapGet("/audit-log", ListAsync).WithTags("Audit log").RequireAuthorization(Roles.Admin);
        return v1;
    }

    private static async Task<IResult> ListAsync(DemoAgentDb db, DateTimeOffset? from, DateTimeOffset? to,
        string? action, [FromQuery(Name = "entity_type")] string? entityType,
        [FromQuery(Name = "entity_id")] Guid? entityId, string? cursor, int? limit, CancellationToken ct)
    {
        var size = limit ?? DefaultPageSize;
        if (size is < 1 or > MaxPageSize)
        {
            throw ApiException.Validation("limit", $"limit must be 1-{MaxPageSize}.");
        }

        var query = db.AuditLog.AsNoTracking();
        query = from is null ? query : query.Where(a => a.At >= from);
        query = to is null ? query : query.Where(a => a.At < to);
        query = string.IsNullOrWhiteSpace(action) ? query : query.Where(a => a.Action.StartsWith(action.Trim()));
        query = string.IsNullOrWhiteSpace(entityType) ? query : query.Where(a => a.EntityType == entityType.Trim());
        query = entityId is null ? query : query.Where(a => a.EntityId == entityId);
        if (cursor is not null)
        {
            var (at, id) = DecodeCursor(cursor);
            query = query.Where(a => a.At < at || (a.At == at && a.Id.CompareTo(id) < 0));
        }

        var rows = await query.OrderByDescending(a => a.At).ThenByDescending(a => a.Id).Take(size + 1)
            .ToListAsync(ct).ConfigureAwait(false);
        var actorIds = rows.Select(r => r.ActorUserId).OfType<Guid>().Distinct().ToList();
        var actors = await db.Users.AsNoTracking().Where(u => actorIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => new AuditActor(u.Id, u.Email, u.DisplayName), ct).ConfigureAwait(false);
        var items = rows.Take(size).Select(a => new AuditEntryDto(a.Id, a.At, a.Action, a.EntityType, a.EntityId,
            a.ActorUserId is { } actor && actors.TryGetValue(actor, out var who) ? who : null,
            a.Before?.RootElement.Clone(), a.After?.RootElement.Clone())).ToList();
        var next = rows.Count > size ? EncodeCursor(items[^1].At, items[^1].Id) : null;
        return Results.Ok(new AuditPage(items, next));
    }

    private static string EncodeCursor(DateTimeOffset at, Guid id) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(at.UtcTicks.ToString(CultureInfo.InvariantCulture) + "|" + id.ToString("N")));

    private static (DateTimeOffset At, Guid Id) DecodeCursor(string cursor)
    {
        try
        {
            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(cursor)).Split('|');
            return (new DateTimeOffset(long.Parse(parts[0], CultureInfo.InvariantCulture), TimeSpan.Zero), Guid.ParseExact(parts[1], "N"));
        }
        catch (Exception ex) when (ex is FormatException or IndexOutOfRangeException or ArgumentOutOfRangeException
                                       or OverflowException)
        {
            throw ApiException.Validation("cursor", "Invalid cursor.");
        }
    }
}
