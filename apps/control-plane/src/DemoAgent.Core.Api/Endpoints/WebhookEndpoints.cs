using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Auth;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Shared.Secrets;
using DemoAgent.Shared.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Endpoints;

/// <summary>
/// /v1/webhooks (03-api.md section 5, ADR 0026): tenant webhook endpoints, stored as core.integrations rows of type
/// <c>webhook</c> with config <c>{url, events, description}</c>. The signing secret lives in the secret store and is
/// shown once on create and rotate. URLs must be public https outside dev (the sender re-checks resolved addresses).
/// Admin only (the URL and events are configuration); every change is audit-logged without the secret.
/// </summary>
internal static class WebhookEndpoints
{
    public const int MaxEndpointsPerTenant = 10;
    public const string SigningSecretKey = "signing_secret";

    public static RouteGroupBuilder MapWebhooks(this RouteGroupBuilder v1)
    {
        var group = v1.MapGroup("/webhooks").WithTags("Webhooks").RequireAuthorization(Roles.Admin);
        group.MapGet("", ListAsync);
        group.MapPost("", CreateAsync).AddEndpointFilter<ValidationFilter<WebhookRequest>>();
        group.MapPut("/{id:guid}", UpdateAsync).AddEndpointFilter<ValidationFilter<WebhookRequest>>();
        group.MapDelete("/{id:guid}", DeleteAsync);
        group.MapPost("/{id:guid}/rotate-secret", RotateAsync);
        return group;
    }

    private static async Task<IResult> ListAsync(DemoAgentDb db, CancellationToken ct)
    {
        var rows = await Webhooks(db).AsNoTracking().OrderBy(i => i.CreatedAt).ThenBy(i => i.Id).ToListAsync(ct).ConfigureAwait(false);
        return Results.Ok(rows.Select(ToResponse));
    }

    private static async Task<IResult> CreateAsync(WebhookRequest body, HttpContext http, DemoAgentDb db, ITenantContext tenant,
        ISecretStore secrets, CancellationToken ct)
    {
        var tenantId = tenant.Require();
        if (await Webhooks(db).CountAsync(ct).ConfigureAwait(false) >= MaxEndpointsPerTenant)
        {
            throw ApiException.Conflict($"A tenant can have at most {MaxEndpointsPerTenant} webhook endpoints.");
        }

        var id = Guid.CreateVersion7();
        var secretRef = SecretRef(tenantId, id);
        var secret = NewSecret();
        await secrets.SetAsync(secretRef, new Dictionary<string, string> { [SigningSecretKey] = secret }, ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var webhook = new Integration
        {
            Id = id, TenantId = tenantId, Type = "webhook", Config = Config(body), SecretRef = secretRef, Status = "connected",
            CreatedAt = now, UpdatedAt = now,
        };
        db.Integrations.Add(webhook);
        await http.AuditAsync(db, tenantId, "webhook.created", "integration", id, null, Audit(body), ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return Results.Created($"/v1/webhooks/{id}", new WebhookSecretResponse(ToResponse(webhook), secret));
    }

    private static async Task<IResult> UpdateAsync(Guid id, WebhookRequest body, HttpContext http, DemoAgentDb db, ITenantContext tenant,
        CancellationToken ct)
    {
        var existing = await FindAsync(db, id, ct).ConfigureAwait(false);
        var before = ToResponse(existing);
        db.Entry(existing).Property(i => i.Config).CurrentValue = Config(body);
        db.Entry(existing).Property(i => i.UpdatedAt).CurrentValue = DateTimeOffset.UtcNow;
        await http.AuditAsync(db, tenant.Require(), "webhook.updated", "integration", id,
            new { before.Url, before.Events, before.Description }, Audit(body), ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return Results.Ok(ToResponse(existing));
    }

    private static async Task<IResult> DeleteAsync(Guid id, HttpContext http, DemoAgentDb db, ITenantContext tenant, ISecretStore secrets,
        CancellationToken ct)
    {
        var existing = await FindAsync(db, id, ct).ConfigureAwait(false);
        if (existing.SecretRef is { } secretRef)
        {
            await secrets.SetAsync(secretRef, new Dictionary<string, string>(), ct).ConfigureAwait(false);
        }

        // Kept as disconnected so its delivery log stays; pending deliveries fail as "endpoint disconnected".
        db.Entry(existing).Property(i => i.Status).CurrentValue = "disconnected";
        db.Entry(existing).Property(i => i.UpdatedAt).CurrentValue = DateTimeOffset.UtcNow;
        await http.AuditAsync(db, tenant.Require(), "webhook.deleted", "integration", id, new { ToResponse(existing).Url }, null, ct)
            .ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> RotateAsync(Guid id, HttpContext http, DemoAgentDb db, ITenantContext tenant, ISecretStore secrets,
        CancellationToken ct)
    {
        var existing = await FindAsync(db, id, ct).ConfigureAwait(false);
        var tenantId = tenant.Require();
        var secretRef = existing.SecretRef ?? SecretRef(tenantId, id);
        var secret = NewSecret();
        await secrets.SetAsync(secretRef, new Dictionary<string, string> { [SigningSecretKey] = secret }, ct).ConfigureAwait(false);
        db.Entry(existing).Property(i => i.SecretRef).CurrentValue = secretRef;
        db.Entry(existing).Property(i => i.UpdatedAt).CurrentValue = DateTimeOffset.UtcNow;
        await http.AuditAsync(db, tenantId, "webhook.secret_rotated", "integration", id, null, null, ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return Results.Ok(new WebhookSecretResponse(ToResponse(existing), secret));
    }

    private static IQueryable<Integration> Webhooks(DemoAgentDb db) =>
        db.Integrations.Where(i => i.Type == "webhook" && i.Status != "disconnected");

    private static async Task<Integration> FindAsync(DemoAgentDb db, Guid id, CancellationToken ct) =>
        await Webhooks(db).FirstOrDefaultAsync(i => i.Id == id, ct).ConfigureAwait(false) ?? throw ApiException.NotFound("Webhook");

    private static string SecretRef(Guid tenantId, Guid id) => $"tenant/{tenantId:D}/integrations/webhook/{id:D}";

    /// <summary><c>whsec_</c> + 32 random bytes, base64url (same format as the Integrations service).</summary>
    private static string NewSecret() =>
        "whsec_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static JsonDocument Config(WebhookRequest body) => JsonDocument.Parse(new JsonObject
    {
        ["url"] = body.Url,
        ["events"] = new JsonArray([.. body.Events.Select(e => (JsonNode)e)]),
        ["description"] = body.Description,
    }.ToJsonString());

    private static object Audit(WebhookRequest body) => new { body.Url, body.Events, body.Description };

    internal static WebhookResponse ToResponse(Integration i)
    {
        var root = i.Config.RootElement;
        var url = root.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString()! : string.Empty;
        var events = root.TryGetProperty("events", out var e) && e.ValueKind == JsonValueKind.Array
            ? [.. e.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!)]
            : Array.Empty<string>();
        var description = root.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
        return new WebhookResponse(i.Id, url, events, description, i.Status, i.CreatedAt, i.UpdatedAt);
    }
}
