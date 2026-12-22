extern alias integrations;

using System.Text.Json.Nodes;
using integrations::DemoAgent.Integrations.Crm;
using integrations::DemoAgent.Integrations.Data;
using integrations::DemoAgent.Integrations.OAuth;
using Microsoft.Extensions.Logging.Abstractions;

namespace DemoAgent.UnitTests.Integrations;

public sealed class CrmSyncTests
{
    private static readonly Guid Tenant = Guid.CreateVersion7();
    private readonly MemoryStore _store = new();
    private readonly MemorySecrets _secrets = new();
    private readonly FakeOAuthTokenClient _tokens = new();
    private readonly TestClock _clock = TestOptions.Clock();
    private readonly FakeCrmConnector _hubspot = new("hubspot");

    private static CrmLead Lead => new("priya@acme.com", "Priya", null, null, null, null, "warm", null, "AI demo", "note",
        DateTimeOffset.UnixEpoch);

    [Fact]
    public async Task Success_creates_fields_once_and_returns_record_id()
    {
        var integration = await ConnectedAsync(expiresInSeconds: 3600);
        var sync = Sync();

        var first = await sync.SyncAsync(integration, Lead, 0, default);
        var second = await sync.SyncAsync(_store.Integrations[0], Lead, 0, default);

        Assert.Equal(DeliveryResult.Succeeded, first.Status);
        Assert.Equal(1, first.Attempts);
        Assert.StartsWith("fake-hubspot-", first.ExternalId, StringComparison.Ordinal);
        Assert.Equal(DeliveryResult.Succeeded, second.Status);
        Assert.Equal(1, _hubspot.FieldCalls);
        Assert.True((bool)_store.Integrations[0].Config[CrmFields.FieldsReady]!);
        Assert.Single(_hubspot.Contacts);
        Assert.Equal(2, _hubspot.Notes.Count);
    }

    [Fact]
    public async Task Transient_failures_are_retried_up_to_three_tries()
    {
        var integration = await ConnectedAsync(expiresInSeconds: 3600);
        _hubspot.FailNext(CrmFailure.Transient, CrmFailure.Transient);
        var ok = await Sync().SyncAsync(integration, Lead, 0, default);
        Assert.Equal(DeliveryResult.Succeeded, ok.Status);
        Assert.Equal(3, ok.Attempts);

        _hubspot.FailNext(CrmFailure.Transient, CrmFailure.Transient, CrmFailure.Transient);
        var failed = await Sync().SyncAsync(_store.Integrations[0], Lead, 3, default);
        Assert.Equal(DeliveryResult.Failed, failed.Status);
        Assert.Equal(6, failed.Attempts);
        Assert.Equal(503, failed.StatusCode);
        Assert.Contains("Transient", failed.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Permanent_failure_is_not_retried()
    {
        var integration = await ConnectedAsync(expiresInSeconds: 3600);
        _hubspot.FailNext(CrmFailure.Permanent);
        var result = await Sync().SyncAsync(integration, Lead, 0, default);
        Assert.Equal(DeliveryResult.Failed, result.Status);
        Assert.Equal(1, result.Attempts);
    }

    [Fact]
    public async Task Auth_failure_refreshes_the_token_and_retries()
    {
        var integration = await ConnectedAsync(expiresInSeconds: 3600);
        _hubspot.FailNext(CrmFailure.Auth);

        var result = await Sync().SyncAsync(integration, Lead, 0, default);

        Assert.Equal(DeliveryResult.Succeeded, result.Status);
        Assert.Contains("refresh:hubspot", _tokens.Calls);
        Assert.Equal("fake-access-hubspot-1", _hubspot.Tokens.Last());
        var stored = _secrets.Values[integration.SecretRef!];
        Assert.Equal("fake-access-hubspot-1", stored[CrmCredentials.AccessToken]);
        // The vendor sent no new refresh token: the old one is kept.
        Assert.Equal("refresh-0", stored[CrmCredentials.RefreshToken]);
    }

    [Fact]
    public async Task Expiring_token_is_refreshed_before_the_call()
    {
        var integration = await ConnectedAsync(expiresInSeconds: 60);
        await Sync().SyncAsync(integration, Lead, 0, default);
        Assert.Single(_tokens.Calls, c => c == "refresh:hubspot");
    }

    [Fact]
    public async Task Missing_credentials_fail_and_mark_the_integration_in_error()
    {
        var integration = _store.Add(Tenant, "hubspot", secretRef: "tenant/x/integrations/hubspot/oauth");
        var result = await Sync().SyncAsync(integration, Lead, 0, default);
        Assert.Equal(DeliveryResult.Failed, result.Status);
        Assert.Contains("reconnect", result.Error, StringComparison.Ordinal);
        Assert.Equal("error", _store.Integrations[0].Status);
    }

    [Fact]
    public async Task Unknown_type_fails_without_calls()
    {
        var integration = _store.Add(Tenant, "dynamics");
        var result = await Sync().SyncAsync(integration, Lead, 2, default);
        Assert.Equal(DeliveryResult.Failed, result.Status);
        Assert.Equal(2, result.Attempts);
    }

    [Fact]
    public async Task Freshsales_uses_the_api_key()
    {
        var fresh = new FakeCrmConnector("freshsales");
        _secrets.Values["fs"] = new Dictionary<string, string> { [CrmCredentials.ApiKey] = "k-123" };
        var integration = _store.Add(Tenant, "freshsales", new JsonObject { ["domain"] = "acme" }, "fs");
        var result = await Sync(fresh).SyncAsync(integration, Lead, 0, default);
        Assert.Equal(DeliveryResult.Succeeded, result.Status);
        Assert.Equal("k-123", Assert.Single(fresh.Tokens));

        _secrets.Values["fs"] = new Dictionary<string, string>();
        Assert.Equal(DeliveryResult.Failed, (await Sync(fresh).SyncAsync(integration, Lead, 0, default)).Status);
    }

    [Fact]
    public async Task Rejected_refresh_asks_for_reconnect()
    {
        var integration = await ConnectedAsync(expiresInSeconds: 3600);
        _secrets.Values[integration.SecretRef!] = new Dictionary<string, string> { [CrmCredentials.AccessToken] = "" };
        var result = await Sync().SyncAsync(integration, Lead, 0, default);
        Assert.Equal(DeliveryResult.Failed, result.Status);
        Assert.Contains("no refresh token", result.Error, StringComparison.Ordinal);
    }

    private async Task<IntegrationRecord> ConnectedAsync(int expiresInSeconds)
    {
        var secretRef = CrmCredentials.OAuthSecretRef(Tenant, "hubspot");
        await _secrets.SetAsync(secretRef, Credentials().ToSecret(new OAuthTokens("access-0", "refresh-0", expiresInSeconds, null, null), null),
            default);
        return _store.Add(Tenant, "hubspot", new JsonObject(), secretRef);
    }

    private CrmCredentials Credentials() => new(_secrets, _tokens, TestOptions.Create(), _clock);

    private CrmSyncService Sync(ICrmConnector? connector = null) =>
        new(new CrmConnectorRegistry([connector ?? _hubspot]), Credentials(), _store, TestOptions.Create(), _clock,
            NullLogger<CrmSyncService>.Instance);
}
