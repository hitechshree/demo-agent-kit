using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DemoAgent.Core.Api.Seed;
using R = DemoAgent.Core.Api.Auth.Roles;

namespace DemoAgent.IntegrationTests.Api;

/// <summary>Onboarding status, audit log read and link list (task 3.2, ADR 0033).</summary>
[Collection(ApiTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class OnboardingAuditApiTests(ApiFixture api)
{
    private static readonly object Map = new
    {
        notes = "onboarding",
        pages = new[] { new { page_key = "home", url_pattern = "/", title = "Home", purpose = "Start", reach_steps = Array.Empty<object>(), key_elements = Array.Empty<object>() } },
        features = Array.Empty<object>(),
    };

    private async Task<Guid> NewAppAsync(string name)
    {
        var created = await ApiAssert.Ok(await api.Client(R.Admin).PostJson("/v1/apps", AppApiTests.NewApp(name)), HttpStatusCode.Created);
        return created.GetProperty("id").GetGuid();
    }

    private static JsonElement Step(JsonElement status, string key) =>
        status.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("key").GetString() == key);

    [Fact]
    public async Task Onboarding_status_follows_credentials_and_publish_and_tracks_time_to_live()
    {
        var app = await NewAppAsync("Onboarding app");
        var viewer = api.Client(R.Viewer);
        var fresh = await ApiAssert.Ok(await viewer.GetAsync(new Uri($"/v1/apps/{app}/onboarding", UriKind.Relative)));
        Assert.True(Step(fresh, "app").GetProperty("done").GetBoolean());
        Assert.False(Step(fresh, "credentials").GetProperty("done").GetBoolean());
        Assert.False(Step(fresh, "map").GetProperty("done").GetBoolean());
        Assert.True(Step(fresh, "persona").GetProperty("done").GetBoolean()); // the dev seed has a persona
        Assert.Equal(JsonValueKind.Null, fresh.GetProperty("live_at").ValueKind);
        Assert.Equal(JsonValueKind.Null, fresh.GetProperty("time_to_live_s").ValueKind);

        var admin = api.Client(R.Admin);
        await ApiAssert.Ok(await admin.PutJson($"/v1/apps/{app}/credentials", new { username = "demo", password = "pw-not-echoed" }),
            HttpStatusCode.NoContent);
        using (var put = new HttpRequestMessage(HttpMethod.Put, $"/v1/apps/{app}/maps/1") { Content = JsonContent.Create(Map, options: ApiAssert.Snake) })
        {
            put.Headers.TryAddWithoutValidation("If-None-Match", "*");
            await ApiAssert.Ok(await admin.SendAsync(put), HttpStatusCode.Created);
        }

        await ApiAssert.Ok(await admin.PostAsync(new Uri($"/v1/apps/{app}/maps/1/publish", UriKind.Relative), null));

        var live = await ApiAssert.Ok(await viewer.GetAsync(new Uri($"/v1/apps/{app}/onboarding", UriKind.Relative)));
        Assert.True(Step(live, "credentials").GetProperty("done").GetBoolean());
        Assert.NotEqual(JsonValueKind.Null, Step(live, "credentials").GetProperty("done_at").ValueKind);
        Assert.True(Step(live, "map").GetProperty("done").GetBoolean());
        Assert.NotEqual(JsonValueKind.Null, live.GetProperty("live_at").ValueKind);
        Assert.True(live.GetProperty("time_to_live_s").GetInt64() >= 0);
        Assert.True(live.GetProperty("completed_steps").GetInt32() >= 4);
        Assert.DoesNotContain("pw-not-echoed", live.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Onboarding_status_is_tenant_scoped()
    {
        await ApiAssert.NotFound(await api.Client(R.Viewer, api.TenantB).GetAsync(
            new Uri($"/v1/apps/{DevSeeder.FixtureAppId}/onboarding", UriKind.Relative)));
        var own = await ApiAssert.Ok(await api.Client(R.Viewer, api.TenantB).GetAsync(new Uri($"/v1/apps/{api.AppB}/onboarding", UriKind.Relative)));
        Assert.Equal(api.AppB, own.GetProperty("app_id").GetGuid());
    }

    [Fact]
    public async Task Audit_log_lists_changes_newest_first_with_actor_filters_and_paging()
    {
        var app = await NewAppAsync("Audited app");
        var admin = api.Client(R.Admin);
        await ApiAssert.Ok(await admin.PutJson($"/v1/apps/{app}/credentials", new { username = "u", password = "secret-1" }), HttpStatusCode.NoContent);
        await ApiAssert.Ok(await admin.PutJson($"/v1/apps/{app}/credentials", new { username = "u", password = "secret-2" }), HttpStatusCode.NoContent);

        var page = await ApiAssert.Ok(await admin.GetAsync(new Uri($"/v1/audit-log?entity_id={app}&action=app.credentials.set&limit=1", UriKind.Relative)));
        var items = page.GetProperty("items");
        Assert.Equal(1, items.GetArrayLength());
        Assert.Equal("app.credentials.set", items[0].GetProperty("action").GetString());
        Assert.Equal(DevSeeder.OwnerUserId, items[0].GetProperty("actor").GetProperty("id").GetGuid());
        var cursor = page.GetProperty("next_cursor").GetString()!;
        var second = await ApiAssert.Ok(await admin.GetAsync(new Uri($"/v1/audit-log?entity_id={app}&action=app.credentials.set&limit=1&cursor={Uri.EscapeDataString(cursor)}", UriKind.Relative)));
        Assert.Equal(1, second.GetProperty("items").GetArrayLength());
        Assert.NotEqual(items[0].GetProperty("id").GetGuid(), second.GetProperty("items")[0].GetProperty("id").GetGuid());
        Assert.True(items[0].GetProperty("at").GetDateTimeOffset() >= second.GetProperty("items")[0].GetProperty("at").GetDateTimeOffset());
        Assert.Equal(JsonValueKind.Null, second.GetProperty("next_cursor").ValueKind);

        var filtered = await ApiAssert.Ok(await admin.GetAsync(new Uri("/v1/audit-log?action=app.credentials&entity_type=target_app", UriKind.Relative)));
        // The action filter is a prefix: other tests of the shared tenant add app.credentials.totp_* entries (ADR 0041).
        var actions = filtered.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("action").GetString()).ToList();
        Assert.Contains("app.credentials.set", actions);
        Assert.All(actions, a => Assert.StartsWith("app.credentials", a, StringComparison.Ordinal));
        Assert.DoesNotContain("secret-1", filtered.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Audit_log_is_admin_only_validated_and_tenant_scoped()
    {
        await ApiAssert.Forbidden(await api.Client(R.Editor).GetAsync(new Uri("/v1/audit-log", UriKind.Relative)));
        await ApiAssert.Invalid(await api.Client(R.Admin).GetAsync(new Uri("/v1/audit-log?limit=0", UriKind.Relative)), "limit");
        await ApiAssert.Invalid(await api.Client(R.Admin).GetAsync(new Uri("/v1/audit-log?cursor=%25%25", UriKind.Relative)), "cursor");

        var app = await NewAppAsync("Tenant A only");
        await ApiAssert.Ok(await api.Client(R.Admin).PutJson($"/v1/apps/{app}/credentials", new { username = "u", password = "p" }), HttpStatusCode.NoContent);
        var other = await ApiAssert.Ok(await api.Client(R.Admin, api.TenantB).GetAsync(new Uri($"/v1/audit-log?entity_id={app}", UriKind.Relative)));
        Assert.Equal(0, other.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task Links_are_listed_without_tokens_and_tenant_scoped()
    {
        var created = await ApiAssert.Ok(await api.Client(R.Editor).PostJson("/v1/links", new
        {
            app_id = DevSeeder.FixtureAppId, prefill = new { name = "Listed Lead", company = "Acme" }, max_uses = 3,
        }), HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        var url = created.GetProperty("url").GetString()!;
        var token = url[(url.LastIndexOf('/') + 1)..];

        var list = await ApiAssert.Ok(await api.Client(R.Editor).GetAsync(new Uri($"/v1/links?app_id={DevSeeder.FixtureAppId}", UriKind.Relative)));
        var row = list.EnumerateArray().Single(l => l.GetProperty("id").GetGuid() == id);
        Assert.Equal("Listed Lead", row.GetProperty("prefill").GetProperty("name").GetString());
        Assert.Equal(3, row.GetProperty("max_uses").GetInt32());
        Assert.Equal(0, row.GetProperty("uses").GetInt32());
        Assert.DoesNotContain(token, list.ToString(), StringComparison.Ordinal);

        await ApiAssert.Forbidden(await api.Client(R.Viewer).GetAsync(new Uri("/v1/links", UriKind.Relative)));
        var other = await ApiAssert.Ok(await api.Client(R.Editor, api.TenantB).GetAsync(new Uri("/v1/links", UriKind.Relative)));
        Assert.DoesNotContain(other.EnumerateArray(), l => l.GetProperty("id").GetGuid() == id);
    }
}
