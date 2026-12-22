extern alias integrations;

using System.Net;
using System.Web;
using DemoAgent.Shared.Integrations;
using integrations::DemoAgent.Integrations.Crm;
using integrations::DemoAgent.Integrations.Data;
using integrations::DemoAgent.Integrations.OAuth;
using Microsoft.Extensions.Logging.Abstractions;

namespace DemoAgent.UnitTests.Integrations;

public sealed class OAuthTests
{
    private static readonly Uri SfLogin = new("https://login.salesforce.com");
    private static readonly Uri ZohoAccounts = new("https://accounts.zoho.com");
    private readonly MemoryStore _store = new();
    private readonly MemorySecrets _secrets = new();
    private readonly FakeOps _ops = new();
    private readonly FakeOAuthTokenClient _tokens = new();
    private readonly Dictionary<string, FakeCrmConnector> _crms = OAuthProviders.CrmTypes.ToDictionary(t => t, t => new FakeCrmConnector(t));

    [Fact]
    public void Pkce_challenge_is_base64url_sha256_of_the_verifier() =>
        // Expected value computed independently: base64url(sha256(verifier)) without padding (Python hashlib).
        Assert.Equal("oVSGh3hWvWRpHH0laSZhdsjnfwE9KPZNgzH41X8wcRc",
            OAuthProviders.CodeChallenge("dBjftJeZ4CVP-mJ92K1R7lCMeHCN1sEtCuThO7NUpzM"));

    [Fact]
    public void Tokens_are_random_base64url_and_state_hash_is_hex()
    {
        var a = OAuthProviders.NewToken();
        Assert.Equal(43, a.Length);
        Assert.NotEqual(a, OAuthProviders.NewToken());
        Assert.Matches("^[A-Za-z0-9_-]+$", a);
        Assert.Matches("^[0-9a-f]{64}$", OAuthProviders.HashState(a));
    }

    [Fact]
    public void Salesforce_authorize_url_has_pkce_and_state()
    {
        var provider = OAuthProviders.Get(OAuthProviders.Salesforce, SfLogin, ZohoAccounts);
        var url = OAuthProviders.AuthorizeUrl(provider, "cid", OAuthProviders.RedirectUri(new Uri("https://api.demo.test"), "salesforce"),
            "st", "verifier-verifier-verifier-verifier-verifier");
        var q = HttpUtility.ParseQueryString(url.Query);
        Assert.Equal("https://login.salesforce.com/services/oauth2/authorize", url.GetLeftPart(UriPartial.Path));
        Assert.Equal("code", q["response_type"]);
        Assert.Equal("cid", q["client_id"]);
        Assert.Equal("st", q["state"]);
        Assert.Equal("S256", q["code_challenge_method"]);
        Assert.Equal("https://api.demo.test/v1/hooks/oauth/salesforce/callback", q["redirect_uri"]);
        Assert.Equal("api refresh_token", q["scope"]);
    }

    [Fact]
    public void HubSpot_and_Zoho_authorize_urls()
    {
        var hub = OAuthProviders.AuthorizeUrl(OAuthProviders.Get("hubspot", SfLogin, ZohoAccounts), "c", new Uri("https://x.test/cb"), "s", "v");
        Assert.Equal("app.hubspot.com", hub.Host);
        Assert.Null(HttpUtility.ParseQueryString(hub.Query)["code_challenge"]);
        Assert.Contains("crm.schemas.contacts.write", HttpUtility.ParseQueryString(hub.Query)["scope"], StringComparison.Ordinal);
        var zoho = OAuthProviders.AuthorizeUrl(OAuthProviders.Get("zoho", SfLogin, new Uri("https://accounts.zoho.eu")), "c",
            new Uri("https://x.test/cb"), "s", "v");
        var q = HttpUtility.ParseQueryString(zoho.Query);
        Assert.Equal("accounts.zoho.eu", zoho.Host);
        Assert.Equal("offline", q["access_type"]);
        Assert.Equal("consent", q["prompt"]);
        Assert.Throws<ArgumentOutOfRangeException>(() => OAuthProviders.Get("freshsales", SfLogin, ZohoAccounts));
    }

    [Fact]
    public async Task Callback_connects_stores_tokens_only_in_the_secret_store_and_creates_fields()
    {
        var tenant = Guid.CreateVersion7();
        var user = Guid.CreateVersion7();
        _ops.States["salesforce:" + OAuthProviders.HashState("state-1")] = new ConsumedOAuthState(tenant, "verifier", user);

        var outcome = await Service().CompleteAsync("salesforce", FakeOAuthTokenClient.FakeCode, "state-1", null, null, default);

        Assert.Equal(InstallOutcome.Connected, outcome);
        var integration = Assert.Single(_store.Integrations);
        Assert.Equal(tenant, integration.TenantId);
        Assert.Equal("https://fake-dev-ed.my.salesforce.com", (string?)integration.Config["instance_url"]);
        Assert.Equal(user.ToString("D"), (string?)integration.Config["connected_by"]);
        Assert.True((bool)integration.Config[CrmFields.FieldsReady]!);
        Assert.DoesNotContain("fake-access", integration.Config.ToJsonString(), StringComparison.Ordinal);
        var secret = _secrets.Values[CrmCredentials.OAuthSecretRef(tenant, "salesforce")];
        Assert.StartsWith("fake-access-salesforce", secret[CrmCredentials.AccessToken], StringComparison.Ordinal);
        Assert.Equal(1, _crms["salesforce"].FieldCalls);

        // Single use: the same state again is expired.
        Assert.Equal(InstallOutcome.Expired,
            await Service().CompleteAsync("salesforce", FakeOAuthTokenClient.FakeCode, "state-1", null, null, default));
    }

    [Fact]
    public async Task Callback_outcomes_for_bad_input()
    {
        Assert.Equal(InstallOutcome.Expired, await Service().CompleteAsync("hubspot", "c", null, null, null, default));
        Assert.Equal(InstallOutcome.Expired, await Service().CompleteAsync("freshsales", "c", "s", null, null, default));
        Assert.Equal(InstallOutcome.Expired, await Service().CompleteAsync("hubspot", "c", "unknown", null, null, default));

        var tenant = Guid.CreateVersion7();
        _ops.States["hubspot:" + OAuthProviders.HashState("s2")] = new ConsumedOAuthState(tenant, "v", null);
        Assert.Equal(InstallOutcome.Denied, await Service().CompleteAsync("hubspot", null, "s2", "access_denied", null, default));

        _ops.States["hubspot:" + OAuthProviders.HashState("s3")] = new ConsumedOAuthState(tenant, "v", null);
        Assert.Equal(InstallOutcome.Failed, await Service().CompleteAsync("hubspot", "wrong-code", "s3", null, null, default));
        Assert.Empty(_store.Integrations);
        Assert.Empty(_secrets.Values);
    }

    [Fact]
    public async Task Zoho_ignores_a_forged_accounts_server()
    {
        var tenant = Guid.CreateVersion7();
        _ops.States["zoho:" + OAuthProviders.HashState("z")] = new ConsumedOAuthState(tenant, "v", null);
        Assert.Equal(InstallOutcome.Connected,
            await Service().CompleteAsync("zoho", FakeOAuthTokenClient.FakeCode, "z", null, "https://accounts.evil.io", default));
        var config = Assert.Single(_store.Integrations).Config;
        Assert.Equal("https://accounts.zoho.com", (string?)config["accounts_server"]);
        Assert.Equal("https://www.zohoapis.com", (string?)config["api_domain"]);

        _ops.States["zoho:" + OAuthProviders.HashState("z2")] = new ConsumedOAuthState(tenant, "v", null);
        await Service().CompleteAsync("zoho", FakeOAuthTokenClient.FakeCode, "z2", null, "https://accounts.zoho.eu", default);
        Assert.Equal("https://accounts.zoho.eu", (string?)Assert.Single(_store.Integrations).Config["accounts_server"]);
    }

    [Fact]
    public async Task Field_failure_keeps_the_connection()
    {
        var tenant = Guid.CreateVersion7();
        _crms["hubspot"].FailNext(CrmFailure.Permanent);
        _ops.States["hubspot:" + OAuthProviders.HashState("f")] = new ConsumedOAuthState(tenant, "v", null);
        Assert.Equal(InstallOutcome.Connected, await Service().CompleteAsync("hubspot", FakeOAuthTokenClient.FakeCode, "f", null, null, default));
        var integration = Assert.Single(_store.Integrations);
        Assert.Equal("connected", integration.Status);
        Assert.StartsWith("custom fields not created yet", _store.LastErrors[integration.Id], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Http_token_client_posts_the_documented_form()
    {
        var handler = new RecordingHandler().On(HttpMethod.Post, "/services/oauth2/token", HttpStatusCode.OK,
            """{"access_token":"a1","refresh_token":"r1","instance_url":"https://x.my.salesforce.com","token_type":"Bearer"}""");
        var client = new HttpOAuthTokenClient(new HttpClient(handler), _ => ("cid", "csecret"));
        var provider = OAuthProviders.Get("salesforce", SfLogin, ZohoAccounts);

        var tokens = await client.ExchangeCodeAsync(provider, "code1", new Uri("https://api.test/cb"), "ver", default);

        Assert.Equal(new OAuthTokens("a1", "r1", null, "https://x.my.salesforce.com", null), tokens);
        var form = HttpUtility.ParseQueryString(handler.Requests[0].Body!);
        Assert.Equal("authorization_code", form["grant_type"]);
        Assert.Equal("code1", form["code"]);
        Assert.Equal("ver", form["code_verifier"]);
        Assert.Equal("cid", form["client_id"]);
        Assert.Equal("csecret", form["client_secret"]);

        handler.Requests.Clear();
        handler.On(HttpMethod.Post, "/oauth/v1/token", HttpStatusCode.OK, """{"access_token":"a1","expires_in":1800}""");
        var refreshed = await client.RefreshAsync(OAuthProviders.Get("hubspot", SfLogin, ZohoAccounts), "r1", default);
        Assert.Equal("a1", refreshed.AccessToken);
        Assert.Equal("refresh_token", HttpUtility.ParseQueryString(handler.Requests[0].Body!)["grant_type"]);
    }

    [Fact]
    public async Task Http_token_client_needs_configured_client_and_hides_errors()
    {
        var provider = OAuthProviders.Get("hubspot", SfLogin, ZohoAccounts);
        var none = new HttpOAuthTokenClient(new HttpClient(new RecordingHandler()), _ => (null, null));
        Assert.Equal(CrmFailure.Permanent, (await Assert.ThrowsAsync<CrmException>(() => none.RefreshAsync(provider, "r", default))).Failure);

        var handler = new RecordingHandler().On(HttpMethod.Post, "/oauth/v1/token", HttpStatusCode.BadRequest, """{"error":"invalid_grant","code":"abc"}""");
        var client = new HttpOAuthTokenClient(new HttpClient(handler), _ => ("c", "s"));
        var ex = await Assert.ThrowsAsync<CrmException>(() => client.RefreshAsync(provider, "r", default));
        Assert.DoesNotContain("abc", ex.Message, StringComparison.Ordinal);
    }

    private OAuthInstallService Service()
    {
        var options = TestOptions.Create();
        var clock = TestOptions.Clock();
        var credentials = new CrmCredentials(_secrets, _tokens, options, clock);
        var registry = new CrmConnectorRegistry(_crms.Values);
        var sync = new CrmSyncService(registry, credentials, _store, options, clock, NullLogger<CrmSyncService>.Instance);
        return new OAuthInstallService(_ops, _tokens, credentials, _secrets, _store, registry, sync, options, clock,
            NullLogger<OAuthInstallService>.Instance);
    }
}
