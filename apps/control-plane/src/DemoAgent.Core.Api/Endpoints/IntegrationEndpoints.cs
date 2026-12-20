using System.Text.Json;
using System.Text.Json.Nodes;
using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Auth;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Shared.Hosting;
using DemoAgent.Shared.Http;
using DemoAgent.Shared.Integrations;
using DemoAgent.Shared.Secrets;
using DemoAgent.Shared.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Endpoints;

/// <summary>
/// /v1/integrations (task 3.3, ADR 0026): list connections; start a HubSpot/Salesforce/Zoho OAuth install (the
/// Integrations service finishes it at /v1/hooks/oauth/{type}/callback); connect Freshsales with an API key;
/// disconnect. Reads: viewer; changes: admin, audit-logged without secret values.
/// </summary>
internal static class IntegrationEndpoints
{
    public const string FakeAuthorizeCode = "fake-code";

    public static RouteGroupBuilder MapIntegrations(this RouteGroupBuilder v1)
    {
        var group = v1.MapGroup("/integrations").WithTags("Integrations");
        group.MapGet("", ListAsync).RequireAuthorization(Roles.Viewer);
        group.MapPost("/{type}/install", InstallAsync).RequireAuthorization(Roles.Admin);
        group.MapPut("/freshsales", ConnectFreshsalesAsync).RequireAuthorization(Roles.Admin)
            .AddEndpointFilter<ValidationFilter<FreshsalesConnectRequest>>();
        group.MapDelete("/{id:guid}", DisconnectAsync).RequireAuthorization(Roles.Admin);
        group.MapDeliveryLog();
        return group;
    }

    private static async Task<IResult> ListAsync(DemoAgentDb db, CancellationToken ct)
    {
        var rows = await db.Integrations.AsNoTracking().Where(i => i.Status != "disconnected")
            .OrderBy(i => i.CreatedAt).ThenBy(i => i.Id).ToListAsync(ct).ConfigureAwait(false);
        return Results.Ok(rows.Select(ToResponse));
    }

    private static async Task<IResult> InstallAsync(string type, HttpContext http, DemoAgentDb db, ITenantContext tenant,
        IConfiguration config, CancellationToken ct)
    {
        if (!OAuthProviders.OAuthTypes.Contains(type))
        {
            throw ApiException.Validation("type", "type must be hubspot, salesforce or zoho (Freshsales uses PUT /v1/integrations/freshsales).");
        }

        var settings = CrmInstallSettings.From(config, DeploymentEnvironment.IsDevelopmentLike(config));
        var clientId = settings.ClientIds.GetValueOrDefault(type);
        if (string.IsNullOrEmpty(clientId) && !settings.Fake)
        {
            throw new ApiException(ErrorCodes.NoCapacity, StatusCodes.Status503ServiceUnavailable, "Integration not configured",
                $"The {type} OAuth app is not configured on this deployment.");
        }

        var tenantId = tenant.Require();
        var state = OAuthProviders.NewToken();
        var verifier = OAuthProviders.NewToken();
        var expires = DateTimeOffset.UtcNow + OAuthProviders.StateLifetime;
        var userId = await http.CurrentUserIdAsync(db, ct).ConfigureAwait(false);
        db.OAuthStates.Add(new OAuthState
        {
            Id = Guid.CreateVersion7(), TenantId = tenantId, Type = type, StateHash = OAuthProviders.HashState(state),
            CodeVerifier = verifier, CreatedBy = userId, ExpiresAt = expires,
        });
        await http.AuditAsync(db, tenantId, "integration.install_started", "integration", null, null, new { type }, ct)
            .ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        var redirect = OAuthProviders.RedirectUri(settings.PublicBaseUrl, type);
        var url = string.IsNullOrEmpty(clientId)
            // Fake connectors (local/dev/test): skip the vendor and land on our callback with the fake code.
            ? new Uri($"{redirect.AbsoluteUri}?code={FakeAuthorizeCode}&state={Uri.EscapeDataString(state)}")
            : OAuthProviders.AuthorizeUrl(OAuthProviders.Get(type, settings.SalesforceLogin, settings.ZohoAccounts), clientId, redirect,
                state, verifier);
        return Results.Ok(new InstallResponse(url, expires));
    }

    private static async Task<IResult> ConnectFreshsalesAsync(FreshsalesConnectRequest body, HttpContext http, DemoAgentDb db,
        ITenantContext tenant, ISecretStore secrets, CancellationToken ct)
    {
        var tenantId = tenant.Require();
        var secretRef = $"tenant/{tenantId:D}/integrations/{OAuthProviders.Freshsales}/api";
        await secrets.SetAsync(secretRef, new Dictionary<string, string> { ["api_key"] = body.ApiKey }, ct).ConfigureAwait(false);
        var config = JsonDocument.Parse(new JsonObject { ["domain"] = body.Domain, ["fields_ready"] = false }.ToJsonString());
        var existing = await db.Integrations.FirstOrDefaultAsync(i => i.Type == OAuthProviders.Freshsales && i.Status != "disconnected", ct)
            .ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var integration = new Integration
        {
            Id = existing?.Id ?? Guid.CreateVersion7(), TenantId = tenantId, Type = OAuthProviders.Freshsales, Config = config,
            SecretRef = secretRef, Status = "connected", CreatedAt = existing?.CreatedAt ?? now, UpdatedAt = now,
        };
        if (existing is null)
        {
            db.Integrations.Add(integration);
        }
        else
        {
            db.Entry(existing).CurrentValues.SetValues(integration);
        }

        await http.AuditAsync(db, tenantId, "integration.connected", "integration", integration.Id, null,
            new { type = OAuthProviders.Freshsales, domain = body.Domain }, ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return Results.Ok(ToResponse(integration));
    }

    private static async Task<IResult> DisconnectAsync(Guid id, HttpContext http, DemoAgentDb db, ITenantContext tenant,
        ISecretStore secrets, CancellationToken ct)
    {
        var existing = await db.Integrations.FirstOrDefaultAsync(i => i.Id == id && i.Status != "disconnected", ct).ConfigureAwait(false)
            ?? throw ApiException.NotFound("Integration");
        var tenantId = tenant.Require();
        if (existing.SecretRef is { } secretRef)
        {
            // The store has no delete; an empty secret makes the old tokens unusable by any service.
            await secrets.SetAsync(secretRef, new Dictionary<string, string>(), ct).ConfigureAwait(false);
        }

        db.Entry(existing).Property(i => i.Status).CurrentValue = "disconnected";
        db.Entry(existing).Property(i => i.UpdatedAt).CurrentValue = DateTimeOffset.UtcNow;
        await http.AuditAsync(db, tenantId, "integration.disconnected", "integration", id, new { type = existing.Type }, null, ct)
            .ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return Results.NoContent();
    }

    internal static IntegrationResponse ToResponse(Integration i) => new(
        i.Id, i.Type, i.Status, Json.El(i.Config), !string.IsNullOrEmpty(i.SecretRef), i.LastError, i.CreatedAt, i.UpdatedAt);
}
