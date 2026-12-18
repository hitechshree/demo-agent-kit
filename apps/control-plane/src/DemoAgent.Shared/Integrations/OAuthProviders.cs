using System.Security.Cryptography;
using System.Text;

namespace DemoAgent.Shared.Integrations;

/// <summary>
/// The CRMs installed with OAuth (HubSpot, Salesforce, Zoho CRM), shared by Core.Api (authorize URL) and Integrations
/// (code exchange, refresh). Freshsales uses an API key instead. Also the state and PKCE helpers (RFC 7636).
/// </summary>
public static class OAuthProviders
{
    public const string HubSpot = "hubspot";
    public const string Salesforce = "salesforce";
    public const string Zoho = "zoho";
    public const string Freshsales = "freshsales";

    /// <summary>How long an install may take between the authorize URL and the callback.</summary>
    public static readonly TimeSpan StateLifetime = TimeSpan.FromMinutes(10);

    public static readonly IReadOnlySet<string> OAuthTypes = new HashSet<string>(StringComparer.Ordinal) { HubSpot, Salesforce, Zoho };

    public static readonly IReadOnlySet<string> CrmTypes =
        new HashSet<string>(StringComparer.Ordinal) { HubSpot, Salesforce, Zoho, Freshsales };

    private static readonly Dictionary<string, string> None = [];

    /// <param name="salesforceLoginUrl">https://login.salesforce.com, https://test.salesforce.com or a My Domain URL.</param>
    /// <param name="zohoAccountsUrl">The Zoho accounts server of the tenant's data centre, e.g. https://accounts.zoho.eu.</param>
    public static OAuthProvider Get(string type, Uri salesforceLoginUrl, Uri zohoAccountsUrl)
    {
        ArgumentNullException.ThrowIfNull(salesforceLoginUrl);
        ArgumentNullException.ThrowIfNull(zohoAccountsUrl);
        return type switch
        {
            HubSpot => new OAuthProvider(HubSpot, new Uri("https://app.hubspot.com/oauth/authorize"),
                new Uri("https://api.hubapi.com/oauth/v1/token"),
                "oauth crm.objects.contacts.read crm.objects.contacts.write crm.schemas.contacts.read "
                + "crm.schemas.contacts.write crm.objects.companies.read crm.objects.companies.write", ' ', UsesPkce: false, None),
            Salesforce => new OAuthProvider(Salesforce, new Uri(salesforceLoginUrl, "/services/oauth2/authorize"),
                new Uri(salesforceLoginUrl, "/services/oauth2/token"), "api refresh_token", ' ', UsesPkce: true, None),
            Zoho => new OAuthProvider(Zoho, new Uri(zohoAccountsUrl, "/oauth/v2/auth"), new Uri(zohoAccountsUrl, "/oauth/v2/token"),
                "ZohoCRM.modules.leads.ALL,ZohoCRM.modules.notes.CREATE,ZohoCRM.settings.fields.ALL", ',', UsesPkce: false,
                new Dictionary<string, string>(StringComparer.Ordinal) { ["access_type"] = "offline", ["prompt"] = "consent" }),
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Not an OAuth CRM."),
        };
    }

    /// <summary><c>{publicBaseUrl}/v1/hooks/oauth/{type}/callback</c> (Gateway routes /v1/hooks/** to Integrations).</summary>
    public static Uri RedirectUri(Uri publicBaseUrl, string type)
    {
        ArgumentNullException.ThrowIfNull(publicBaseUrl);
        return new Uri(publicBaseUrl, $"/v1/hooks/oauth/{type}/callback");
    }

    public static Uri AuthorizeUrl(OAuthProvider provider, string clientId, Uri redirectUri, string state, string codeVerifier)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(redirectUri);
        var query = new List<KeyValuePair<string, string>>
        {
            new("response_type", "code"),
            new("client_id", clientId),
            new("redirect_uri", redirectUri.AbsoluteUri),
            new("scope", provider.Scopes),
            new("state", state),
        };
        if (provider.UsesPkce)
        {
            query.Add(new("code_challenge", CodeChallenge(codeVerifier)));
            query.Add(new("code_challenge_method", "S256"));
        }

        query.AddRange(provider.ExtraAuthorizeParameters);
        var text = string.Join('&', query.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value)));
        return new UriBuilder(provider.AuthorizeEndpoint) { Query = text }.Uri;
    }

    /// <summary>32 random bytes, base64url (43 characters): used for the state and the PKCE verifier.</summary>
    public static string NewToken() => Base64Url(RandomNumberGenerator.GetBytes(32));

    /// <summary>Lower-case hex SHA-256 of the state (what core.oauth_states stores).</summary>
    public static string HashState(string state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(state)));
    }

    public static string CodeChallenge(string codeVerifier)
    {
        ArgumentNullException.ThrowIfNull(codeVerifier);
        return Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier)));
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
