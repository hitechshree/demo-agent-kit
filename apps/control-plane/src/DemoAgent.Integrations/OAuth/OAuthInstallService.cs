using System.Text.Json.Nodes;
using DemoAgent.Integrations.Crm;
using DemoAgent.Integrations.Data;
using DemoAgent.Shared.Integrations;
using DemoAgent.Shared.Secrets;
using Microsoft.Extensions.Options;

namespace DemoAgent.Integrations.OAuth;

/// <summary>
/// Completes a CRM install from the vendor's redirect: consumes the single-use state (which carries the tenant, set
/// when the admin started the install with a JWT, hard rule 7), exchanges the code (PKCE where supported), stores the
/// tokens only in the secret store, records the integration and creates the custom fields.
/// </summary>
public sealed partial class OAuthInstallService(IOpsQueries ops, IOAuthTokenClient tokens, CrmCredentials credentials,
    ISecretStore secrets, IIntegrationStore store, CrmConnectorRegistry connectors, CrmSyncService sync,
    IOptions<IntegrationsOptions> options, TimeProvider clock, ILogger<OAuthInstallService> logger)
{
    public async Task<InstallOutcome> CompleteAsync(string type, string? code, string? state, string? error, string? accountsServer,
        CancellationToken ct)
    {
        if (!OAuthProviders.OAuthTypes.Contains(type) || string.IsNullOrEmpty(state) || state.Length > 200)
        {
            return InstallOutcome.Expired;
        }

        var pending = await ops.ConsumeOAuthStateAsync(type, OAuthProviders.HashState(state), ct).ConfigureAwait(false);
        if (pending is null)
        {
            LogOutcome(type, Guid.Empty, InstallOutcome.Expired);
            return InstallOutcome.Expired;
        }

        if (!string.IsNullOrEmpty(error) || string.IsNullOrEmpty(code) || code.Length > 2048)
        {
            LogOutcome(type, pending.TenantId, InstallOutcome.Denied);
            return InstallOutcome.Denied;
        }

        try
        {
            var config = new JsonObject { ["connected_at"] = clock.GetUtcNow().ToString("O"), [CrmFields.FieldsReady] = false };
            if (pending.CreatedBy is { } user)
            {
                config["connected_by"] = user.ToString("D");
            }

            if (type == OAuthProviders.Zoho)
            {
                // Zoho appends the tenant's data-centre accounts server to the redirect; only Zoho's own hosts are used.
                config[ZohoConnector.AccountsServerKey] = CrmHosts.IsZohoAccountsServer(accountsServer)
                    ? CrmHosts.ZohoAccountsServer(accountsServer).AbsoluteUri.TrimEnd('/')
                    : options.Value.ZohoAccounts.AbsoluteUri.TrimEnd('/');
            }

            var provider = credentials.Provider(type, config);
            var redirect = OAuthProviders.RedirectUri(new Uri(options.Value.PublicBaseUrl), type);
            var issued = await tokens.ExchangeCodeAsync(provider, code, redirect, pending.CodeVerifier, ct).ConfigureAwait(false);
            if (type == OAuthProviders.Salesforce)
            {
                config[SalesforceConnector.InstanceUrlKey] = CrmHosts.SalesforceInstance(issued.InstanceUrl).AbsoluteUri.TrimEnd('/');
            }
            else if (type == OAuthProviders.Zoho)
            {
                config[ZohoConnector.ApiDomainKey] = CrmHosts.ZohoApiDomain(issued.ApiDomain).AbsoluteUri.TrimEnd('/');
            }

            var secretRef = CrmCredentials.OAuthSecretRef(pending.TenantId, type);
            await secrets.SetAsync(secretRef, credentials.ToSecret(issued, null), ct).ConfigureAwait(false);
            var integration = await store.UpsertCrmAsync(pending.TenantId, type, config, secretRef, ct).ConfigureAwait(false);
            await EnsureFieldsAsync(integration, ct).ConfigureAwait(false);
            LogOutcome(type, pending.TenantId, InstallOutcome.Connected);
            return InstallOutcome.Connected;
        }
        catch (CrmException ex)
        {
            LogExchangeFailed(type, pending.TenantId, ex.Failure.ToString(), ex.StatusCode ?? 0);
            return InstallOutcome.Failed;
        }
    }

    /// <summary>Best effort: a field failure leaves the connection usable; the first sync tries again.</summary>
    private async Task EnsureFieldsAsync(IntegrationRecord integration, CancellationToken ct)
    {
        if (connectors.Find(integration.Type) is not { } connector)
        {
            return;
        }

        try
        {
            var connection = await credentials.ConnectionAsync(integration, forceRefresh: false, ct).ConfigureAwait(false);
            await sync.EnsureFieldsAsync(connector, integration, connection, ct).ConfigureAwait(false);
        }
        catch (CrmException ex)
        {
            LogFieldsFailed(integration.Type, integration.TenantId, ex.Failure.ToString(), ex.StatusCode ?? 0);
            await store.UpdateIntegrationAsync(integration.TenantId, integration.Id, integration.Config, "connected",
                "custom fields not created yet: " + ex.Message, ct).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "OAuth install of {Type} for tenant {TenantId}: {Outcome}")]
    private partial void LogOutcome(string type, Guid tenantId, InstallOutcome outcome);

    [LoggerMessage(Level = LogLevel.Warning, Message = "OAuth code exchange for {Type}, tenant {TenantId} failed: {Failure} (HTTP {Status})")]
    private partial void LogExchangeFailed(string type, Guid tenantId, string failure, int status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Custom fields for {Type}, tenant {TenantId} failed: {Failure} (HTTP {Status})")]
    private partial void LogFieldsFailed(string type, Guid tenantId, string failure, int status);
}
