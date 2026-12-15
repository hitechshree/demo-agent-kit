using System.Globalization;
using System.Text;
using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Auth;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Shared.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Endpoints;

/// <summary>
/// The delivery log (ADR 0026): <c>GET /v1/integrations/deliveries</c> (viewer; newest first, cursor paging, filters
/// kind, status, integration_id, session_id), <c>GET .../{id}</c> (admin; includes the signed webhook payload) and
/// <c>POST .../{id}/retry</c> (admin; a failed webhook delivery gets one more attempt now).
/// </summary>
internal static class DeliveryLogEndpoints
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 200;
    private static readonly string[] Kinds = ["crm", "webhook"];
    private static readonly string[] Statuses = ["pending", "succeeded", "failed", "skipped"];

    public static RouteGroupBuilder MapDeliveryLog(this RouteGroupBuilder integrations)
    {
        integrations.MapGet("/deliveries", ListAsync).RequireAuthorization(Roles.Viewer);
        integrations.MapGet("/deliveries/{id:guid}", GetAsync).RequireAuthorization(Roles.Admin);
        integrations.MapPost("/deliveries/{id:guid}/retry", RetryAsync).RequireAuthorization(Roles.Admin);
        return integrations;
    }

    private static async Task<IResult> ListAsync(DemoAgentDb db, string? kind, string? status,
        [Microsoft.AspNetCore.Mvc.FromQuery(Name = "integration_id")] Guid? integrationId,
        [Microsoft.AspNetCore.Mvc.FromQuery(Name = "session_id")] Guid? sessionId, string? cursor, int? limit, CancellationToken ct)
    {
        if (kind is not null && !Kinds.Contains(kind))
        {
            throw ApiException.Validation("kind", "kind must be crm or webhook.");
        }

        if (status is not null && !Statuses.Contains(status))
        {
            throw ApiException.Validation("status", "status must be pending, succeeded, failed or skipped.");
        }

        var size = limit ?? DefaultPageSize;
        if (size is < 1 or > MaxPageSize)
        {
            throw ApiException.Validation("limit", $"limit must be between 1 and {MaxPageSize}.");
        }

        var query = db.IntegrationDeliveries.AsNoTracking();
        query = kind is null ? query : query.Where(d => d.Kind == kind);
        query = status is null ? query : query.Where(d => d.Status == status);
        query = integrationId is null ? query : query.Where(d => d.IntegrationId == integrationId);
        query = sessionId is null ? query : query.Where(d => d.SessionId == sessionId);
        if (cursor is not null)
        {
            var (at, id) = DecodeCursor(cursor);
            query = query.Where(d => d.CreatedAt < at || (d.CreatedAt == at && d.Id.CompareTo(id) < 0));
        }

        var rows = await query.OrderByDescending(d => d.CreatedAt).ThenByDescending(d => d.Id).Take(size + 1)
            .ToListAsync(ct).ConfigureAwait(false);
        var page = rows.Take(size).ToList();
        var types = await TypesAsync(db, page.Select(d => d.IntegrationId), ct).ConfigureAwait(false);
        var items = page.Select(d => ToResponse(d, types.GetValueOrDefault(d.IntegrationId, "unknown"), withPayload: false)).ToList();
        return Results.Ok(new DeliveryPage(items, rows.Count > size ? EncodeCursor(page[^1].CreatedAt, page[^1].Id) : null));
    }

    private static async Task<IResult> GetAsync(Guid id, DemoAgentDb db, CancellationToken ct)
    {
        var delivery = await db.IntegrationDeliveries.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, ct).ConfigureAwait(false)
            ?? throw ApiException.NotFound("Delivery");
        var types = await TypesAsync(db, [delivery.IntegrationId], ct).ConfigureAwait(false);
        return Results.Ok(ToResponse(delivery, types.GetValueOrDefault(delivery.IntegrationId, "unknown"), withPayload: true));
    }

    private static async Task<IResult> RetryAsync(Guid id, HttpContext http, DemoAgentDb db, ITenantContext tenant, CancellationToken ct)
    {
        var delivery = await db.IntegrationDeliveries.FirstOrDefaultAsync(d => d.Id == id, ct).ConfigureAwait(false)
            ?? throw ApiException.NotFound("Delivery");
        if (delivery.Kind != "webhook" || delivery.Status != "failed")
        {
            throw ApiException.Conflict("Only failed webhook deliveries can be retried; CRM syncs are retried by sending the brief again.");
        }

        var endpointLive = await db.Integrations.AnyAsync(i => i.Id == delivery.IntegrationId && i.Status == "connected", ct)
            .ConfigureAwait(false);
        if (!endpointLive)
        {
            throw ApiException.Conflict("The webhook endpoint is disconnected.");
        }

        var now = DateTimeOffset.UtcNow;
        var entry = db.Entry(delivery);
        entry.Property(d => d.Status).CurrentValue = "pending";
        entry.Property(d => d.NextAttemptAt).CurrentValue = now;
        entry.Property(d => d.LockedUntil).CurrentValue = null;
        entry.Property(d => d.CompletedAt).CurrentValue = null;
        entry.Property(d => d.UpdatedAt).CurrentValue = now;
        await http.AuditAsync(db, tenant.Require(), "delivery.retried", "integration_delivery", id, null, null, ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var types = await TypesAsync(db, [delivery.IntegrationId], ct).ConfigureAwait(false);
        return Results.Accepted($"/v1/integrations/deliveries/{id}",
            ToResponse(delivery, types.GetValueOrDefault(delivery.IntegrationId, "unknown"), withPayload: false));
    }

    private static async Task<Dictionary<Guid, string>> TypesAsync(DemoAgentDb db, IEnumerable<Guid> ids, CancellationToken ct)
    {
        var distinct = ids.Distinct().ToList();
        return await db.Integrations.AsNoTracking().Where(i => distinct.Contains(i.Id)).ToDictionaryAsync(i => i.Id, i => i.Type, ct)
            .ConfigureAwait(false);
    }

    private static DeliveryResponse ToResponse(IntegrationDelivery d, string type, bool withPayload) => new(
        d.Id, d.IntegrationId, type, d.Kind, d.EventType, d.EventId, d.SessionId, d.Status, d.Attempts, d.NextAttemptAt,
        d.LastStatusCode, d.LastError, d.ExternalId, d.CreatedAt, d.CompletedAt, withPayload ? Json.ElOrNull(d.Payload) : null);

    private static string EncodeCursor(DateTimeOffset at, Guid id) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(at.UtcTicks.ToString(CultureInfo.InvariantCulture) + "|" + id.ToString("N")));

    private static (DateTimeOffset At, Guid Id) DecodeCursor(string cursor)
    {
        try
        {
            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(cursor)).Split('|');
            return (new DateTimeOffset(long.Parse(parts[0], CultureInfo.InvariantCulture), TimeSpan.Zero), Guid.ParseExact(parts[1], "N"));
        }
        catch (Exception ex) when (ex is FormatException or IndexOutOfRangeException or ArgumentOutOfRangeException or OverflowException)
        {
            throw ApiException.Validation("cursor", "Invalid cursor.");
        }
    }
}
