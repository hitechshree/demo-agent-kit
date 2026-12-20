extern alias integrations;

using System.Text.Json.Nodes;
using DemoAgent.Core.Api.Seed;
using DemoAgent.IntegrationTests.Database;
using integrations::DemoAgent.Integrations.Data;
using Npgsql;

namespace DemoAgent.IntegrationTests.Integrations;

/// <summary>Integrations' SQL against the real schema: RLS on the new tables, delivery idempotency, OAuth state and claim queries.</summary>
[Trait("Category", "Integration")]
public sealed class IntegrationStoreTests(TwoTenantsFixture fixture) : IClassFixture<TwoTenantsFixture>, IAsyncLifetime
{
    private static readonly Guid TenantA = DevSeeder.InternalTenantId;
    private NpgsqlDataSource? _app;
    private NpgsqlDataSource? _ops;

    private PostgresIntegrationStore Store => new(_app ?? throw new InvalidOperationException("Not initialised."));

    private PostgresOpsQueries Ops => new(_ops ?? throw new InvalidOperationException("Not initialised."));

    public Task InitializeAsync()
    {
        _app = NpgsqlDataSource.Create(fixture.Db.ConnectionFor(Roles.App));
        _ops = NpgsqlDataSource.Create(fixture.Db.ConnectionFor(Roles.Ops));
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }

        if (_ops is not null)
        {
            await _ops.DisposeAsync();
        }
    }

    [Fact]
    public async Task Crm_upsert_keeps_one_row_per_type_and_is_tenant_scoped()
    {
        var first = await Store.UpsertCrmAsync(TenantA, "hubspot", new JsonObject { ["a"] = 1 }, "ref-1", default);
        var second = await Store.UpsertCrmAsync(TenantA, "hubspot", new JsonObject { ["a"] = 2 }, "ref-2", default);

        Assert.Equal(first.Id, second.Id);
        Assert.Equal(2, (int?)second.Config["a"]);
        Assert.Contains(await Store.ConnectedAsync(TenantA, default), i => i.Id == first.Id);
        Assert.DoesNotContain(await Store.ConnectedAsync(fixture.TenantB, default), i => i.Id == first.Id);
        Assert.Null(await Store.FindAsync(fixture.TenantB, first.Id, default));
        Assert.Null(await Store.FindAsync(TenantA, fixture.IntegrationB, default));

        await Store.UpdateIntegrationAsync(TenantA, first.Id, new JsonObject(), "error", "reconnect", default);
        Assert.Equal("error", (await Store.FindAsync(TenantA, first.Id, default))!.Status);
        // Updating another tenant's row through tenant A is a no-op.
        await Store.UpdateIntegrationAsync(TenantA, fixture.IntegrationB, new JsonObject(), "error", "x", default);
        Assert.Equal("connected", await fixture.Db.ScalarAsync<string>(
            $"SELECT status FROM core.integrations WHERE id = '{fixture.IntegrationB}'"));
    }

    [Fact]
    public async Task Delivery_is_idempotent_per_endpoint_and_event()
    {
        var webhook = await WebhookAsync(TenantA);
        var eventId = Guid.CreateVersion7();
        var payload = """{"id":"x","type":"session.ended","data":{}}""";
        var (created, isNew) = await Store.StartDeliveryAsync(TenantA,
            new NewDelivery(webhook, "webhook", "session.ended", eventId, null, payload, DateTimeOffset.UtcNow), default);
        var (again, isNewAgain) = await Store.StartDeliveryAsync(TenantA,
            new NewDelivery(webhook, "webhook", "session.ended", eventId, null, payload, DateTimeOffset.UtcNow), default);

        Assert.True(isNew);
        Assert.False(isNewAgain);
        Assert.Equal(created.Id, again.Id);
        Assert.Null(await Store.LoadDeliveryAsync(fixture.TenantB, created.Id, default));

        await Store.FinishAttemptAsync(TenantA, created.Id,
            new DeliveryResult(DeliveryResult.Pending, 1, DateTimeOffset.UtcNow.AddMinutes(1), 503, "HTTP 503", null, DateTimeOffset.UtcNow),
            default);
        var loaded = await Store.LoadDeliveryAsync(TenantA, created.Id, default);
        Assert.Equal((DeliveryResult.Pending, 1), (loaded!.Status, loaded.Attempts));
        Assert.Equal(503, await fixture.Db.ScalarAsync<int>($"SELECT last_status_code FROM core.integration_deliveries WHERE id = '{created.Id}'"));
    }

    [Fact]
    public async Task Delivery_for_another_tenants_integration_is_refused()
    {
        await Assert.ThrowsAnyAsync<PostgresException>(() => Store.StartDeliveryAsync(TenantA,
            new NewDelivery(fixture.IntegrationB, "crm", "brief.ready", Guid.CreateVersion7(), null, null, null), default));
    }

    [Fact]
    public async Task Claim_leases_due_webhooks_of_all_tenants_once()
    {
        var a = await WebhookAsync(TenantA);
        var b = await WebhookAsync(fixture.TenantB);
        var (da, _) = await Store.StartDeliveryAsync(TenantA,
            new NewDelivery(a, "webhook", "brief.ready", Guid.CreateVersion7(), null, "{}", DateTimeOffset.UtcNow.AddSeconds(-1)), default);
        var (db, _) = await Store.StartDeliveryAsync(fixture.TenantB,
            new NewDelivery(b, "webhook", "brief.ready", Guid.CreateVersion7(), null, "{}", DateTimeOffset.UtcNow.AddSeconds(-1)), default);
        var (later, _) = await Store.StartDeliveryAsync(TenantA,
            new NewDelivery(a, "webhook", "brief.ready", Guid.CreateVersion7(), null, "{}", DateTimeOffset.UtcNow.AddHours(1)), default);

        var claimed = await Ops.ClaimDueWebhooksAsync(100, TimeSpan.FromMinutes(2), default);
        Assert.Contains(new ClaimedDelivery(TenantA, da.Id), claimed);
        Assert.Contains(new ClaimedDelivery(fixture.TenantB, db.Id), claimed);
        Assert.DoesNotContain(claimed, c => c.Id == later.Id);
        var again = await Ops.ClaimDueWebhooksAsync(100, TimeSpan.FromMinutes(2), default);
        Assert.DoesNotContain(again, c => c.Id == da.Id || c.Id == db.Id);
    }

    [Fact]
    public async Task OAuth_state_is_single_use_and_expires()
    {
        var hash = new string('a', 63) + "1";
        var expired = new string('a', 63) + "2";
        var user = Guid.CreateVersion7();
        await fixture.Db.ScalarAsync<int>($"""
            INSERT INTO core.oauth_states (id, tenant_id, type, state_hash, code_verifier, created_by, expires_at) VALUES
              ('{Guid.CreateVersion7()}', '{TenantA}', 'salesforce', '{hash}', '{new string('v', 43)}', '{user}', now() + interval '5 minutes'),
              ('{Guid.CreateVersion7()}', '{TenantA}', 'salesforce', '{expired}', '{new string('v', 43)}', NULL, now() - interval '1 minute')
            RETURNING 1
            """);

        Assert.Null(await Ops.ConsumeOAuthStateAsync("hubspot", hash, default));
        Assert.Equal(new ConsumedOAuthState(TenantA, new string('v', 43), user), await Ops.ConsumeOAuthStateAsync("salesforce", hash, default));
        Assert.Null(await Ops.ConsumeOAuthStateAsync("salesforce", hash, default));
        Assert.Null(await Ops.ConsumeOAuthStateAsync("salesforce", expired, default));
        Assert.Equal(0L, await fixture.Db.ScalarAsync<long>($"SELECT count(*) FROM core.oauth_states WHERE state_hash = '{expired}'"));
    }

    [Fact]
    public async Task Lead_reads_visitor_and_brief_and_sets_sync_status()
    {
        var briefId = await fixture.Db.ScalarAsync<Guid>($"SELECT id FROM core.briefs WHERE tenant_id = '{fixture.TenantB}' LIMIT 1");
        var lead = await Store.LeadAsync(fixture.TenantB, briefId, default);
        Assert.NotNull(lead);
        Assert.Equal("v@buyer.test", lead.Email);
        Assert.Equal(fixture.SessionB, lead.SessionId);
        Assert.Null(await Store.LeadAsync(TenantA, briefId, default));

        await Store.SetBriefSyncAsync(fixture.TenantB, briefId, "synced", new JsonObject { ["hubspot"] = new JsonObject { ["status"] = "succeeded" } },
            default);
        Assert.Equal("synced", await fixture.Db.ScalarAsync<string>($"SELECT crm_sync_status FROM core.briefs WHERE id = '{briefId}'"));
    }

    private async Task<Guid> WebhookAsync(Guid tenant)
    {
        var id = Guid.CreateVersion7();
        await fixture.Db.ScalarAsync<int>($$"""
            INSERT INTO core.integrations (id, tenant_id, type, config, status)
            VALUES ('{{id}}', '{{tenant}}', 'webhook', '{"url":"https://h.test/x","events":["brief.ready"]}', 'connected') RETURNING 1
            """);
        return id;
    }
}
