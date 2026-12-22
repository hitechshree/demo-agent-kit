extern alias integrations;

using System.Net;
using System.Text.Json;
using System.Web;
using DemoAgent.Shared.Integrations;
using DemoAgent.Shared.Secrets;
using integrations::DemoAgent.Integrations;
using integrations::DemoAgent.Integrations.Crm;
using integrations::DemoAgent.Integrations.Data;
using integrations::DemoAgent.Integrations.OAuth;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using MsOptions = Microsoft.Extensions.Options.Options;
using R = DemoAgent.Core.Api.Auth.Roles;
using DbRoles = DemoAgent.IntegrationTests.Database.Roles;

namespace DemoAgent.IntegrationTests.Api;

/// <summary>Task 3.3: /v1/integrations, /v1/webhooks and the delivery log (ADR 0026).</summary>
[Collection(ApiTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class IntegrationApiTests(ApiFixture api)
{
    [Fact]
    public async Task Install_then_callback_connects_with_tokens_only_in_the_secret_store()
    {
        var admin = api.Client(R.Admin);
        await ApiAssert.Forbidden(await api.Client(R.Editor).PostJson("/v1/integrations/zoho/install", new { }));
        await ApiAssert.Invalid(await admin.PostJson("/v1/integrations/freshsales/install", new { }), "type");

        var install = await ApiAssert.Ok(await admin.PostJson("/v1/integrations/zoho/install", new { }));
        var url = new Uri(install.GetProperty("authorize_url").GetString()!);
        Assert.Equal("https://demo.test/v1/hooks/oauth/zoho/callback", url.GetLeftPart(UriPartial.Path));
        var query = HttpUtility.ParseQueryString(url.Query);
        Assert.Equal(1L, await api.Db.ScalarAsync<long>(
            $"SELECT count(*) FROM core.oauth_states WHERE state_hash = '{OAuthProviders.HashState(query["state"]!)}' AND tenant_id = '{api.TenantA}'"));

        // The Integrations callback (run in-process against the same database and vault).
        await using var app = NpgsqlDataSource.Create(api.Db.ConnectionFor(DbRoles.App));
        await using var ops = NpgsqlDataSource.Create(api.Db.ConnectionFor(DbRoles.Ops));
        using var secrets = new FileSecretStore(api.SecretPath);
        var outcome = await Callback(app, ops, secrets).CompleteAsync("zoho", query["code"], query["state"], null, null, default);
        Assert.Equal(InstallOutcome.Connected, outcome);

        var list = await ApiAssert.Ok(await api.Client(R.Viewer).GetAsync(new Uri("/v1/integrations", UriKind.Relative)));
        var zoho = list.EnumerateArray().Single(i => i.GetProperty("type").GetString() == "zoho");
        Assert.Equal("connected", zoho.GetProperty("status").GetString());
        Assert.True(zoho.GetProperty("has_secret").GetBoolean());
        Assert.True(zoho.GetProperty("config").GetProperty("fields_ready").GetBoolean());
        Assert.DoesNotContain("fake-access", list.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("fake-access", await api.Db.ScalarAsync<string>(
            $"SELECT config::text FROM core.integrations WHERE tenant_id = '{api.TenantA}' AND type = 'zoho' AND status = 'connected'"),
            StringComparison.Ordinal);
        var stored = await secrets.GetAsync(CrmCredentials.OAuthSecretRef(api.TenantA, "zoho"), default);
        Assert.StartsWith("fake-access-zoho", stored![CrmCredentials.AccessToken], StringComparison.Ordinal);

        // Tenant B cannot see or disconnect it.
        var id = zoho.GetProperty("id").GetGuid();
        await ApiAssert.NotFound(await api.Client(R.Admin, api.TenantB).DeleteAsync(new Uri($"/v1/integrations/{id}", UriKind.Relative)));
        await ApiAssert.Ok(await admin.DeleteAsync(new Uri($"/v1/integrations/{id}", UriKind.Relative)), HttpStatusCode.NoContent);
        Assert.Empty((await secrets.GetAsync(CrmCredentials.OAuthSecretRef(api.TenantA, "zoho"), default))!);
    }

    [Fact]
    public async Task Freshsales_connects_with_an_api_key_that_is_never_returned()
    {
        var admin = api.Client(R.Admin);
        await ApiAssert.Invalid(await admin.PutJson("/v1/integrations/freshsales", new { domain = "Acme.evil", api_key = "k1234567890" }),
            "domain");
        var body = await ApiAssert.Ok(await admin.PutJson("/v1/integrations/freshsales", new { domain = "acme", api_key = "fs_key_1234567890" }));
        Assert.Equal("freshsales", body.GetProperty("type").GetString());
        Assert.DoesNotContain("fs_key_", body.GetRawText(), StringComparison.Ordinal);
        var again = await ApiAssert.Ok(await admin.PutJson("/v1/integrations/freshsales", new { domain = "acme2", api_key = "fs_key_0987654321" }));
        Assert.Equal(body.GetProperty("id").GetGuid(), again.GetProperty("id").GetGuid());
        Assert.DoesNotContain("fs_key_", await api.Db.ScalarAsync<string>(
            $"SELECT string_agg(after::text, ',') FROM core.audit_log WHERE tenant_id = '{api.TenantA}'") ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task Webhook_endpoints_lifecycle_and_secret_shown_once()
    {
        var admin = api.Client(R.Admin);
        await ApiAssert.Invalid(await admin.PostJson("/v1/webhooks", new { url = "https://hooks.tenant-a.test/x", events = new[] { "lead.won" } }),
            "events[0]");
        await ApiAssert.Forbidden(await api.Client(R.Viewer).GetAsync(new Uri("/v1/webhooks", UriKind.Relative)));

        var created = await ApiAssert.Ok(await admin.PostJson("/v1/webhooks",
            new { url = "https://hooks.tenant-a.test/x", events = new[] { "brief.ready", "session.ended" }, description = "CRM bridge" }),
            HttpStatusCode.Created);
        var secret = created.GetProperty("signing_secret").GetString()!;
        Assert.StartsWith("whsec_", secret, StringComparison.Ordinal);
        var id = created.GetProperty("webhook").GetProperty("id").GetGuid();

        var list = await ApiAssert.Ok(await admin.GetAsync(new Uri("/v1/webhooks", UriKind.Relative)));
        Assert.Contains(list.EnumerateArray(), w => w.GetProperty("id").GetGuid() == id);
        Assert.DoesNotContain(secret, list.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(secret, await api.Db.ScalarAsync<string>(
            $"SELECT string_agg(coalesce(after::text, '') || coalesce(before::text, ''), ',') FROM core.audit_log WHERE entity_id = '{id}'"),
            StringComparison.Ordinal);

        var updated = await ApiAssert.Ok(await admin.PutJson($"/v1/webhooks/{id}",
            new { url = "https://hooks.tenant-a.test/y", events = new[] { "meeting.booked" } }));
        Assert.Equal("https://hooks.tenant-a.test/y", updated.GetProperty("url").GetString());
        var rotated = await ApiAssert.Ok(await admin.PostJson($"/v1/webhooks/{id}/rotate-secret", new { }));
        Assert.NotEqual(secret, rotated.GetProperty("signing_secret").GetString());

        await ApiAssert.NotFound(await api.Client(R.Admin, api.TenantB).PutJson($"/v1/webhooks/{id}",
            new { url = "https://evil.test/", events = new[] { "brief.ready" } }));
        await ApiAssert.Ok(await admin.DeleteAsync(new Uri($"/v1/webhooks/{id}", UriKind.Relative)), HttpStatusCode.NoContent);
        await ApiAssert.NotFound(await admin.PostJson($"/v1/webhooks/{id}/rotate-secret", new { }));
    }

    [Fact]
    public async Task Delivery_log_lists_filters_pages_and_retries_only_own_failed_webhooks()
    {
        var webhookA = await IntegrationAsync(api.TenantA, "webhook", "connected");
        var webhookB = await IntegrationAsync(api.TenantB, "webhook", "connected");
        var failedA = await DeliveryAsync(api.TenantA, webhookA, "webhook", "failed");
        var okA = await DeliveryAsync(api.TenantA, webhookA, "webhook", "succeeded");
        var foreign = await DeliveryAsync(api.TenantB, webhookB, "webhook", "failed");
        var viewer = api.Client(R.Viewer);

        var page = await ApiAssert.Ok(await viewer.GetAsync(new Uri($"/v1/integrations/deliveries?integration_id={webhookA}&limit=1",
            UriKind.Relative)));
        var first = page.GetProperty("items")[0];
        Assert.Equal(okA, first.GetProperty("id").GetGuid());
        Assert.Equal("webhook", first.GetProperty("integration_type").GetString());
        Assert.False(first.TryGetProperty("payload", out var p) && p.ValueKind != JsonValueKind.Null);
        var cursor = page.GetProperty("next_cursor").GetString();
        var next = await ApiAssert.Ok(await viewer.GetAsync(new Uri(
            $"/v1/integrations/deliveries?integration_id={webhookA}&limit=1&cursor={Uri.EscapeDataString(cursor!)}", UriKind.Relative)));
        Assert.Equal(failedA, next.GetProperty("items")[0].GetProperty("id").GetGuid());

        var all = await ApiAssert.Ok(await viewer.GetAsync(new Uri("/v1/integrations/deliveries?kind=webhook&status=failed&limit=200",
            UriKind.Relative)));
        Assert.DoesNotContain(all.GetProperty("items").EnumerateArray(), d => d.GetProperty("id").GetGuid() == foreign);
        await ApiAssert.Invalid(await viewer.GetAsync(new Uri("/v1/integrations/deliveries?kind=fax", UriKind.Relative)), "kind");
        await ApiAssert.Invalid(await viewer.GetAsync(new Uri("/v1/integrations/deliveries?cursor=%%%", UriKind.Relative)), "cursor");

        var admin = api.Client(R.Admin);
        var detail = await ApiAssert.Ok(await admin.GetAsync(new Uri($"/v1/integrations/deliveries/{failedA}", UriKind.Relative)));
        Assert.Equal("session.ended", detail.GetProperty("payload").GetProperty("type").GetString());
        await ApiAssert.NotFound(await admin.GetAsync(new Uri($"/v1/integrations/deliveries/{foreign}", UriKind.Relative)));
        await ApiAssert.Forbidden(await api.Client(R.Editor).PostJson($"/v1/integrations/deliveries/{failedA}/retry", new { }));

        await ApiAssert.Ok(await admin.PostJson($"/v1/integrations/deliveries/{failedA}/retry", new { }), HttpStatusCode.Accepted);
        Assert.Equal("pending", await api.Db.ScalarAsync<string>($"SELECT status FROM core.integration_deliveries WHERE id = '{failedA}'"));
        await ApiAssert.Problem(await admin.PostJson($"/v1/integrations/deliveries/{failedA}/retry", new { }), HttpStatusCode.Conflict, "conflict");
        await ApiAssert.NotFound(await admin.PostJson($"/v1/integrations/deliveries/{foreign}/retry", new { }));

        var crm = await IntegrationAsync(api.TenantA, "salesforce", "connected");
        var crmFailed = await DeliveryAsync(api.TenantA, crm, "crm", "failed");
        await ApiAssert.Problem(await admin.PostJson($"/v1/integrations/deliveries/{crmFailed}/retry", new { }), HttpStatusCode.Conflict,
            "conflict");
    }

    [Fact]
    public async Task Persona_booking_provider_is_validated_and_returned()
    {
        var admin = api.Client(R.Admin);
        object Persona(string? provider, string? link) => new
        {
            name = "Booker", display_title = "Guide", voice = new { provider = "piper" }, qualification_fields = Array.Empty<object>(),
            booking_provider = provider, booking_link = link,
        };
        await ApiAssert.Invalid(await admin.PostJson("/v1/personas", Persona("calendly", "https://evil.test/acme")), "booking_link");
        await ApiAssert.Invalid(await admin.PostJson("/v1/personas", Persona("zoom", "https://calendly.com/a")), "booking_provider");
        var created = await ApiAssert.Ok(await admin.PostJson("/v1/personas", Persona("calendly", "https://calendly.com/acme/30min")),
            HttpStatusCode.Created);
        Assert.Equal("calendly", created.GetProperty("booking_provider").GetString());
        var plain = await ApiAssert.Ok(await admin.PostJson("/v1/personas", Persona(null, "https://acme.test/book")), HttpStatusCode.Created);
        Assert.Equal("link", plain.GetProperty("booking_provider").GetString());
        Assert.Equal("calendly", await api.Db.ScalarAsync<string>(
            $"SELECT booking_provider FROM core.personas WHERE id = '{created.GetProperty("id").GetGuid()}'"));
    }

    private static OAuthInstallService Callback(NpgsqlDataSource app, NpgsqlDataSource ops, ISecretStore secrets)
    {
        var options = MsOptions.Create(new IntegrationsOptions
        {
            AppConnection = "x", OpsConnection = "x", PublicBaseUrl = "https://demo.test", AdminConsoleUrl = "https://console.test",
        });
        var store = new PostgresIntegrationStore(app);
        var tokens = new FakeOAuthTokenClient();
        var credentials = new CrmCredentials(secrets, tokens, options, TimeProvider.System);
        var registry = new CrmConnectorRegistry(OAuthProviders.CrmTypes.Select(t => new FakeCrmConnector(t)));
        var sync = new CrmSyncService(registry, credentials, store, options, TimeProvider.System, NullLogger<CrmSyncService>.Instance);
        return new OAuthInstallService(new PostgresOpsQueries(ops), tokens, credentials, secrets, store, registry, sync, options,
            TimeProvider.System, NullLogger<OAuthInstallService>.Instance);
    }

    private async Task<Guid> IntegrationAsync(Guid tenant, string type, string status)
    {
        var id = Guid.CreateVersion7();
        await api.Db.ScalarAsync<int>($$"""
            INSERT INTO core.integrations (id, tenant_id, type, config, status)
            VALUES ('{{id}}', '{{tenant}}', '{{type}}', '{"url":"https://h.test/x","events":["session.ended"]}', '{{status}}') RETURNING 1
            """);
        return id;
    }

    private async Task<Guid> DeliveryAsync(Guid tenant, Guid integration, string kind, string status)
    {
        var id = Guid.CreateVersion7();
        var payload = kind == "webhook" ? "'{\"id\":\"x\",\"type\":\"session.ended\",\"data\":{}}'" : "NULL";
        await api.Db.ScalarAsync<int>($"""
            INSERT INTO core.integration_deliveries (id, tenant_id, integration_id, kind, event_type, event_id, payload, status, attempts)
            VALUES ('{id}', '{tenant}', '{integration}', '{kind}', 'session.ended', '{Guid.CreateVersion7()}', {payload}, '{status}', 6)
            RETURNING 1
            """);
        await Task.Delay(5);
        return id;
    }
}
