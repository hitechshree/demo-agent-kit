using System.Globalization;
using System.Text.Json.Nodes;
using DemoAgent.Integrations.Crm;
using DemoAgent.Integrations.Data;
using DemoAgent.Shared.Integrations;
using DemoAgent.Shared.Secrets;
using Microsoft.Extensions.Options;

namespace DemoAgent.Integrations.OAuth;

/// <summary>
/// Reads a CRM's credentials from the secret store (hard rule 4) and refreshes OAuth access tokens shortly before
/// they expire, or when forced after a 401. Secret layout per integration: OAuth
/// <c>{access_token, refresh_token, expires_at}</c> (unix seconds, empty when unknown); Freshsales <c>{api_key}</c>.
/// </summary>
public sealed class CrmCredentials(ISecretStore secrets, IOAuthTokenClient tokens, IOptions<IntegrationsOptions> options, TimeProvider clock)
{
    public const string AccessToken = "access_token";
    public const string RefreshToken = "refresh_token";
    public const string ExpiresAt = "expires_at";
    public const string ApiKey = "api_key";
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(2);

    /// <summary>Where an OAuth CRM's tokens live: <c>tenant/{tenant}/integrations/{type}/oauth</c>.</summary>
    public static string OAuthSecretRef(Guid tenantId, string type) => $"tenant/{tenantId:D}/integrations/{type}/oauth";

    public OAuthProvider Provider(string type, JsonObject config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var accounts = config[ZohoConnector.AccountsServerKey] is JsonValue v && v.TryGetValue<string>(out var server)
            ? CrmHosts.ZohoAccountsServer(server)
            : options.Value.ZohoAccounts;
        return OAuthProviders.Get(type, options.Value.SalesforceLogin, accounts);
    }

    public async Task<CrmConnection> ConnectionAsync(IntegrationRecord integration, bool forceRefresh, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(integration);
        if (string.IsNullOrEmpty(integration.SecretRef)
            || await secrets.GetAsync(integration.SecretRef, ct).ConfigureAwait(false) is not { } secret)
        {
            throw new CrmException(CrmFailure.Permanent, $"{integration.Type}: credentials are missing; reconnect the integration");
        }

        if (integration.Type == OAuthProviders.Freshsales)
        {
            return secret.TryGetValue(ApiKey, out var key) && key.Length > 0
                ? new CrmConnection(integration.Type, key, integration.Config)
                : throw new CrmException(CrmFailure.Permanent, "freshsales: API key is missing; reconnect the integration");
        }

        var access = secret.GetValueOrDefault(AccessToken);
        if (!forceRefresh && !string.IsNullOrEmpty(access) && !Expiring(secret.GetValueOrDefault(ExpiresAt)))
        {
            return new CrmConnection(integration.Type, access, integration.Config);
        }

        if (secret.GetValueOrDefault(RefreshToken) is not { Length: > 0 } refresh)
        {
            throw new CrmException(CrmFailure.Permanent, $"{integration.Type}: no refresh token; reconnect the integration");
        }

        OAuthTokens renewed;
        try
        {
            renewed = await tokens.RefreshAsync(Provider(integration.Type, integration.Config), refresh, ct).ConfigureAwait(false);
        }
        catch (CrmException ex) when (ex.Failure != CrmFailure.Transient)
        {
            // invalid_grant: the tenant revoked the app or the refresh token expired.
            throw new CrmException(CrmFailure.Permanent, $"{integration.Type}: token refresh rejected; reconnect the integration",
                ex.StatusCode, ex);
        }

        await secrets.SetAsync(integration.SecretRef, ToSecret(renewed, refresh), ct).ConfigureAwait(false);
        return new CrmConnection(integration.Type, renewed.AccessToken, integration.Config);
    }

    /// <summary>The secret to store for a token response (keeps the old refresh token when none is returned).</summary>
    public Dictionary<string, string> ToSecret(OAuthTokens tokens, string? previousRefresh)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        var expires = tokens.ExpiresInSeconds is { } seconds
            ? clock.GetUtcNow().AddSeconds(seconds).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)
            : string.Empty;
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [AccessToken] = tokens.AccessToken,
            [RefreshToken] = tokens.RefreshToken ?? previousRefresh ?? string.Empty,
            [ExpiresAt] = expires,
        };
    }

    private bool Expiring(string? expiresAt) =>
        long.TryParse(expiresAt, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unix)
        && DateTimeOffset.FromUnixTimeSeconds(unix) - RefreshMargin <= clock.GetUtcNow();
}
