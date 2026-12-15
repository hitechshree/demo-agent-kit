using System.Net;
using DemoAgent.Core.Api.Seed;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using R = DemoAgent.Core.Api.Auth.Roles;

namespace DemoAgent.IntegrationTests.Api;

/// <summary>Regression tests for the task 1.2 code and security review findings (ADR 0012).</summary>
[Collection(ApiTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ReviewRegressionApiTests(ApiFixture api)
{
    private static object Body(string email) => new
    {
        app_id = DevSeeder.FixtureAppId, channel = "widget", visitor = new { name = "Mallory", email, company = "Evil" },
    };

    private static HttpClient Widget(HttpClient client)
    {
        client.DefaultRequestHeaders.Add("X-Widget-Key", ApiFixture.WidgetKeyA);
        client.DefaultRequestHeaders.Add("Origin", ApiFixture.OriginA);
        return client;
    }

    [Fact]
    public async Task Anonymous_session_creation_is_rate_limited()
    {
        await using var limited = api.Factory.WithWebHostBuilder(w => w.UseSetting("WIDGET_RATE_LIMIT_PER_HOUR", "2"));
        var client = Widget(limited.CreateClient());
        await ApiAssert.Ok(await client.PostJson("/v1/sessions", Body("rl1@acme.test")), HttpStatusCode.Created);
        await ApiAssert.Ok(await client.PostJson("/v1/sessions", Body("rl2@acme.test")), HttpStatusCode.Created);
        var third = await client.PostJson("/v1/sessions", Body("rl3@acme.test"));
        await ApiAssert.Problem(third, HttpStatusCode.TooManyRequests, "rate_limited");
        Assert.True(third.Headers.RetryAfter is not null);
    }

    [Fact]
    public async Task Anonymous_input_does_not_overwrite_an_existing_visitor()
    {
        var widget = Widget(api.Anonymous());
        await ApiAssert.Ok(await widget.PostJson("/v1/sessions", new
        {
            app_id = DevSeeder.FixtureAppId, channel = "widget", visitor = new { name = "Real Ceo", email = "ceo@bigcorp.test", company = "BigCorp" },
        }), HttpStatusCode.Created);
        await ApiAssert.Ok(await widget.PostJson("/v1/sessions", Body("CEO@bigcorp.test")), HttpStatusCode.Created);

        await using var db = api.DbA();
        var visitor = await db.Visitors.SingleAsync(v => v.Email == "ceo@bigcorp.test");
        Assert.Equal("Real Ceo", visitor.Name);
        Assert.Equal("BigCorp", visitor.Company);
        Assert.Equal(2, await db.Sessions.CountAsync(s => s.VisitorId == visitor.Id));
    }

    [Fact]
    public async Task Concurrent_sessions_for_a_new_email_share_one_visitor()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ =>
            Widget(api.Anonymous()).PostJson("/v1/sessions", Body("race@acme.test"))));
        Assert.All(results, r => Assert.Equal(HttpStatusCode.Created, r.StatusCode));
        await using var db = api.DbA();
        Assert.Equal(1, await db.Visitors.CountAsync(v => v.Email == "race@acme.test"));
    }

    [Fact]
    public async Task No_capacity_gives_the_link_use_back()
    {
        var link = await ApiAssert.Ok(await api.Client(R.Editor).PostJson("/v1/links", new
        {
            app_id = DevSeeder.FixtureAppId, prefill = new { email = "once@acme.test" }, max_uses = 1,
        }), HttpStatusCode.Created);
        var token = link.GetProperty("url").GetString()!.Split('/')[^1];
        api.Fakes.HasCapacity = false;
        try
        {
            await ApiAssert.Problem(await api.Anonymous().PostJson("/v1/sessions", new { channel = "link", link_token = token }),
                HttpStatusCode.ServiceUnavailable, "no_capacity");
        }
        finally
        {
            api.Fakes.HasCapacity = true;
        }

        await ApiAssert.Ok(await api.Anonymous().PostJson("/v1/sessions", new { channel = "link", link_token = token }),
            HttpStatusCode.Created);
    }

    [Fact]
    public async Task Token_of_another_tenant_with_a_widget_key_is_forbidden_not_500()
    {
        var client = Widget(api.Client(R.Admin, api.TenantB));
        await ApiAssert.Forbidden(await client.PostJson("/v1/sessions", Body("x@acme.test")));
    }

    [Fact]
    public async Task Editing_a_knowledge_source_keeps_its_ingestion_state()
    {
        var editor = api.Client(R.Editor);
        var created = await ApiAssert.Ok(await editor.PostJson("/v1/knowledge-sources", new { type = "url", uri = "https://docs.keep.test" }),
            HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        await using (var ops = api.Db.CreateDb(DemoAgent.IntegrationTests.Database.Roles.Ops, tenant: null))
        {
            await ops.KnowledgeSources.Where(s => s.Id == id).ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Status, "ready").SetProperty(x => x.ChunkCount, 300));
        }

        var updated = await ApiAssert.Ok(await editor.PutJson($"/v1/knowledge-sources/{id}",
            new { type = "url", uri = "https://docs.keep.test", title = "Renamed" }));
        Assert.Equal("ready", updated.GetProperty("status").GetString());
        Assert.Equal(300, updated.GetProperty("chunk_count").GetInt32());
    }

    [Fact]
    public async Task Null_collections_are_validation_errors_not_500()
    {
        var admin = api.Client(R.Admin);
        await ApiAssert.Invalid(await admin.PutJson($"/v1/apps/{DevSeeder.FixtureAppId}/maps/90",
            new { notes = "x" }), "pages");
        await ApiAssert.Invalid(await admin.PostJson("/v1/apps", new { name = "A", base_url = "https://a.test" }), "url_allowlist");
    }

    [Fact]
    public async Task Bad_cursors_are_400()
    {
        var viewer = api.Client(R.Viewer);
        var huge = Convert.ToBase64String("99999999999999999999999|00000000000000000000000000000000"u8.ToArray());
        await ApiAssert.Invalid(await viewer.GetAsync(new Uri($"/v1/sessions?cursor={Uri.EscapeDataString(huge)}", UriKind.Relative)), "cursor");
    }

    [Fact]
    public async Task Export_accepts_the_email_in_the_body()
    {
        var export = await ApiAssert.Ok(await api.Client(R.Owner).PostJson("/v1/privacy/export-visitor", new { email = "nobody@acme.test" }));
        Assert.Equal(0, export.GetProperty("visitors").GetArrayLength());
        await ApiAssert.Invalid(await api.Client(R.Owner).GetAsync(
            new Uri("/v1/privacy/export-visitor?email=" + Uri.EscapeDataString("Name <a@b.test>"), UriKind.Relative)), "email");
    }

    [Fact]
    public async Task Delete_visitor_scrubs_link_prefill()
    {
        await ApiAssert.Ok(await api.Client(R.Editor).PostJson("/v1/links", new
        {
            app_id = DevSeeder.FixtureAppId, prefill = new { name = "Gone", email = "gone@acme.test" },
        }), HttpStatusCode.Created);
        await ApiAssert.Ok(await api.Client(R.Admin).PostJson("/v1/privacy/delete-visitor", new { email = "Gone@acme.test" }),
            HttpStatusCode.Accepted);
        await using var db = api.DbA();
        var prefills = await db.LinkTokens.Select(l => l.Prefill).ToListAsync();
        Assert.DoesNotContain(prefills, p => p.RootElement.ToString().Contains("gone@acme.test", StringComparison.Ordinal));
    }
}
