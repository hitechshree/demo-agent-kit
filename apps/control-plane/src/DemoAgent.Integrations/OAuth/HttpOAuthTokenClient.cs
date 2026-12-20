using System.Text.Json;
using System.Text.Json.Nodes;
using DemoAgent.Integrations.Crm;
using DemoAgent.Shared.Integrations;

namespace DemoAgent.Integrations.OAuth;

/// <summary>
/// RFC 6749 token requests (form POST, client secret in the body as HubSpot, Salesforce and Zoho document). Failures
/// are <see cref="CrmException"/>s with the status only: token endpoint bodies can echo codes and are never logged.
/// </summary>
public sealed class HttpOAuthTokenClient(HttpClient http, Func<string, (string? Id, string? Secret)> clients) : IOAuthTokenClient
{
    public Task<OAuthTokens> ExchangeCodeAsync(OAuthProvider provider, string code, Uri redirectUri, string codeVerifier,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(redirectUri);
        var form = new List<KeyValuePair<string, string>>
        {
            new("grant_type", "authorization_code"), new("code", code), new("redirect_uri", redirectUri.AbsoluteUri),
        };
        if (provider.UsesPkce)
        {
            form.Add(new("code_verifier", codeVerifier));
        }

        return PostAsync(provider, form, "exchange code", ct);
    }

    public Task<OAuthTokens> RefreshAsync(OAuthProvider provider, string refreshToken, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return PostAsync(provider, [new("grant_type", "refresh_token"), new("refresh_token", refreshToken)], "refresh token", ct);
    }

    private async Task<OAuthTokens> PostAsync(OAuthProvider provider, List<KeyValuePair<string, string>> form, string operation,
        CancellationToken ct)
    {
        var (id, secret) = clients(provider.Type);
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(secret))
        {
            throw new CrmException(CrmFailure.Permanent, $"{provider.Type} OAuth client is not configured");
        }

        form.Add(new("client_id", id));
        form.Add(new("client_secret", secret));
        using var request = new HttpRequestMessage(HttpMethod.Post, provider.TokenEndpoint) { Content = new FormUrlEncodedContent(form) };
        var json = await CrmHttp.SendAsync(http, request, provider.Type, operation, ct).ConfigureAwait(false);
        return Parse(json, provider.Type, operation);
    }

    internal static OAuthTokens Parse(JsonNode? json, string vendor, string operation)
    {
        var access = CrmHttp.RequireString(json, vendor, operation, "access_token");
        int? expires = json?["expires_in"] is JsonValue e && e.GetValueKind() == JsonValueKind.Number ? e.GetValue<int>() : null;
        return new OAuthTokens(access, Optional(json, "refresh_token"), expires, Optional(json, "instance_url"), Optional(json, "api_domain"));
    }

    private static string? Optional(JsonNode? json, string name) =>
        json?[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
}
