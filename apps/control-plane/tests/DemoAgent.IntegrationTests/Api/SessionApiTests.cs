using System.Net;
using System.Text.Json;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Core.Api.Seed;
using Microsoft.EntityFrameworkCore;
using R = DemoAgent.Core.Api.Auth.Roles;

namespace DemoAgent.IntegrationTests.Api;

[Collection(ApiTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class SessionApiTests(ApiFixture api)
{
    private HttpClient Widget(string key = ApiFixture.WidgetKeyA, string origin = ApiFixture.OriginA)
    {
        var client = api.Anonymous();
        client.DefaultRequestHeaders.Add("X-Widget-Key", key);
        client.DefaultRequestHeaders.Add("Origin", origin);
        return client;
    }

    private static object WidgetBody(string? email = "priya@acme.test") => new
    {
        app_id = DevSeeder.FixtureAppId,
        channel = "widget",
        visitor = new { name = "Priya", email, company = "Acme" },
        language = "en",
        page_url = "https://www.tenant-a.test/pricing",
        utm = new Dictionary<string, string> { ["source"] = "google" },
    };

    private async Task<Guid> StartWidgetSessionAsync(string email)
    {
        var created = await ApiAssert.Ok(await Widget().PostJson("/v1/sessions", WidgetBody(email)), HttpStatusCode.Created);
        return created.GetProperty("session_id").GetGuid();
    }

    [Fact]
    public async Task Widget_starts_a_session_with_a_worker()
    {
        var response = await ApiAssert.Ok(await Widget().PostJson("/v1/sessions", WidgetBody()), HttpStatusCode.Created);
        Assert.Equal("wss://lk.test", response.GetProperty("livekit_url").GetString());
        Assert.Equal("visitor-token", response.GetProperty("token").GetString());
        Assert.Equal("Ava", response.GetProperty("persona").GetProperty("name").GetString());
        var id = response.GetProperty("session_id").GetGuid();

        await using var db = api.DbA();
        var session = await db.Sessions.SingleAsync(s => s.Id == id);
        Assert.Equal("assigned", session.Status);
        Assert.Equal("w-1", session.WorkerId);
        var visitor = await db.Visitors.SingleAsync(v => v.Id == session.VisitorId);
        Assert.Equal("priya@acme.test", visitor.Email);
        var requested = await db.SessionEvents.SingleAsync(e => e.SessionId == id && e.Type == "session.requested");
        Assert.Equal("google", requested.Payload.RootElement.GetProperty("utm").GetProperty("source").GetString());
    }

    [Fact]
    public async Task Widget_key_and_origin_are_enforced()
    {
        await ApiAssert.Problem(await Widget(key: "pk_test_unknownunknownunknown").PostJson("/v1/sessions", WidgetBody()),
            HttpStatusCode.Unauthorized, "unauthorized");
        await ApiAssert.Forbidden(await Widget(origin: "https://evil.test").PostJson("/v1/sessions", WidgetBody()));
        await ApiAssert.NotFound(await Widget(key: ApiFixture.WidgetKeyB, origin: "https://b.test").PostJson("/v1/sessions", WidgetBody()));
        await ApiAssert.Invalid(await Widget().PostJson("/v1/sessions", new { channel = "meeting" }), "channel");
        await ApiAssert.Invalid(await Widget().PostJson("/v1/sessions", new
        {
            app_id = DevSeeder.FixtureAppId, channel = "widget", visitor = new { email = "nope" },
        }), "visitor.email");
    }

    [Fact]
    public async Task No_capacity_fails_the_session_with_retry_after()
    {
        api.Fakes.HasCapacity = false;
        try
        {
            var response = await Widget().PostJson("/v1/sessions", WidgetBody("late@acme.test"));
            await ApiAssert.Problem(response, HttpStatusCode.ServiceUnavailable, "no_capacity");
            Assert.Equal("5", response.Headers.RetryAfter?.ToString());
            await using var db = api.DbA();
            Assert.Contains(db.Sessions, s => s.Status == "failed" && s.EndReason == "no_capacity");
        }
        finally
        {
            api.Fakes.HasCapacity = true;
        }
    }

    [Fact]
    public async Task Share_link_starts_a_session_until_it_is_used_up()
    {
        var link = await ApiAssert.Ok(await api.Client(R.Editor).PostJson("/v1/links", new
        {
            app_id = DevSeeder.FixtureAppId, prefill = new { name = "Raj", email = "raj@beta.test", company = "Beta" }, max_uses = 1,
        }), HttpStatusCode.Created);
        var url = link.GetProperty("url").GetString()!;
        var token = url[(url.LastIndexOf('/') + 1)..];

        var created = await ApiAssert.Ok(await api.Anonymous().PostJson("/v1/sessions", new { channel = "link", link_token = token }),
            HttpStatusCode.Created);
        await using (var db = api.DbA())
        {
            var session = await db.Sessions.SingleAsync(s => s.Id == created.GetProperty("session_id").GetGuid());
            Assert.Equal("link", session.Channel);
            Assert.Equal("raj@beta.test", (await db.Visitors.SingleAsync(v => v.Id == session.VisitorId)).Email);
        }

        await ApiAssert.Forbidden(await api.Anonymous().PostJson("/v1/sessions", new { channel = "link", link_token = token }));
        await ApiAssert.NotFound(await api.Anonymous().PostJson("/v1/sessions", new { channel = "link", link_token = "unknown-token" }));
    }

    [Fact]
    public async Task Admin_reads_lists_and_ends_sessions()
    {
        var id = await StartWidgetSessionAsync("list@acme.test");
        var viewer = api.Client(R.Viewer);
        var detail = await ApiAssert.Ok(await viewer.GetAsync(new Uri($"/v1/sessions/{id}", UriKind.Relative)));
        Assert.Equal("assigned", detail.GetProperty("session").GetProperty("status").GetString());
        Assert.Equal("list@acme.test", detail.GetProperty("session").GetProperty("visitor").GetProperty("email").GetString());

        var page = await ApiAssert.Ok(await viewer.GetAsync(new Uri("/v1/sessions?q=list@acme&channel=widget", UriKind.Relative)));
        Assert.Single(page.GetProperty("items").EnumerateArray());

        var events = await ApiAssert.Ok(await viewer.GetAsync(new Uri($"/v1/sessions/{id}/events", UriKind.Relative)));
        Assert.Equal("session.requested", events.GetProperty("items")[0].GetProperty("type").GetString());

        await ApiAssert.Forbidden(await viewer.PostJson($"/v1/sessions/{id}/end", new { reason = "admin_ended" }));
        await ApiAssert.Invalid(await api.Client(R.Admin).PostJson($"/v1/sessions/{id}/end", new { reason = "Bad Reason!" }), "reason");
        await ApiAssert.Ok(await api.Client(R.Admin).PostJson($"/v1/sessions/{id}/end", new { reason = "admin_ended" }), HttpStatusCode.Accepted);
        Assert.Contains((id, "admin_ended"), api.Fakes.Ended);
        await ApiAssert.Problem(await api.Client(R.Admin).PostJson($"/v1/sessions/{id}/end", new { reason = "admin_ended" }),
            HttpStatusCode.Conflict, "conflict");
    }

    [Fact]
    public async Task Session_list_pages_with_a_cursor()
    {
        for (var i = 0; i < 3; i++)
        {
            await StartWidgetSessionAsync($"page{i}@cursor.test");
        }

        var viewer = api.Client(R.Viewer);
        var first = await ApiAssert.Ok(await viewer.GetAsync(new Uri("/v1/sessions?q=cursor.test&limit=2", UriKind.Relative)));
        Assert.Equal(2, first.GetProperty("items").GetArrayLength());
        var cursor = first.GetProperty("next_cursor").GetString();
        var second = await ApiAssert.Ok(await viewer.GetAsync(new Uri($"/v1/sessions?q=cursor.test&limit=2&cursor={Uri.EscapeDataString(cursor!)}", UriKind.Relative)));
        Assert.Single(second.GetProperty("items").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, second.GetProperty("next_cursor").ValueKind);
        var ids = first.GetProperty("items").EnumerateArray().Concat(second.GetProperty("items").EnumerateArray())
            .Select(s => s.GetProperty("id").GetGuid()).ToHashSet();
        Assert.Equal(3, ids.Count);

        await ApiAssert.Invalid(await viewer.GetAsync(new Uri("/v1/sessions?cursor=%%%", UriKind.Relative)), "cursor");
        await ApiAssert.Invalid(await viewer.GetAsync(new Uri("/v1/sessions?limit=999", UriKind.Relative)), "limit");
    }

    [Fact]
    public async Task Live_sessions_list_and_stream()
    {
        var id = await StartWidgetSessionAsync("live@acme.test");
        await using (var db = api.DbA())
        {
            await db.Sessions.Where(s => s.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "live"));
        }

        var live = await ApiAssert.Ok(await api.Client(R.Viewer).GetAsync(new Uri("/v1/sessions/live", UriKind.Relative)));
        Assert.Contains(live.EnumerateArray(), s => s.GetProperty("id").GetGuid() == id);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var response = await api.Client(R.Viewer).GetAsync(new Uri("/v1/sessions/live/stream", UriKind.Relative),
            HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cts.Token));
        string? data = null;
        while (data is null && await reader.ReadLineAsync(cts.Token) is { } line)
        {
            data = line.StartsWith("data: ", StringComparison.Ordinal) ? line[6..] : null;
        }

        Assert.Contains(JsonDocument.Parse(data!).RootElement.EnumerateArray(), s => s.GetProperty("id").GetGuid() == id);
    }

    [Fact]
    public async Task Another_tenants_sessions_are_not_found()
    {
        var id = await StartWidgetSessionAsync("hidden@acme.test");
        var b = api.Client(R.Admin, api.TenantB);
        await ApiAssert.NotFound(await b.GetAsync(new Uri($"/v1/sessions/{id}", UriKind.Relative)));
        await ApiAssert.NotFound(await b.GetAsync(new Uri($"/v1/sessions/{id}/events", UriKind.Relative)));
        await ApiAssert.NotFound(await b.PostJson($"/v1/sessions/{id}/end", new { reason = "admin_ended" }));
        var page = await ApiAssert.Ok(await b.GetAsync(new Uri("/v1/sessions", UriKind.Relative)));
        Assert.DoesNotContain(page.GetProperty("items").EnumerateArray(), s => s.GetProperty("id").GetGuid() == id);
    }

    [Fact]
    public async Task Quota_hard_stop_blocks_new_sessions()
    {
        // The internal plan allows 1000 minutes (ADR 0027); the hard stop is the owner's setting.
        var owner = api.Client(R.Owner);
        var now = DateTimeOffset.UtcNow;
        await using (var ops = api.Db.CreateDb(DemoAgent.IntegrationTests.Database.Roles.Ops, tenant: null))
        {
            ops.UsageMonthly.Add(new UsageMonthly { TenantId = api.TenantA, Month = new DateOnly(now.Year, now.Month, 1), Minutes = 999 });
            await ops.SaveChangesAsync();
        }

        try
        {
            await ApiAssert.Forbidden(await api.Client(R.Admin).PutJson("/v1/usage/settings", new { hard_stop = true }));
            var settings = await ApiAssert.Ok(await owner.PutJson("/v1/usage/settings", new { hard_stop = true }));
            Assert.True(settings.GetProperty("hard_stop").GetBoolean());
            Assert.False(settings.GetProperty("blocked").GetBoolean());
            await ApiAssert.Ok(await Widget().PostJson("/v1/sessions", WidgetBody("under-quota@acme.test")), HttpStatusCode.Created);

            await using (var ops = api.Db.CreateDb(DemoAgent.IntegrationTests.Database.Roles.Ops, tenant: null))
            {
                await ops.UsageMonthly.Where(u => u.TenantId == api.TenantA).ExecuteUpdateAsync(u => u.SetProperty(x => x.Minutes, 1000m));
            }

            var problem = await ApiAssert.Problem(await Widget().PostJson("/v1/sessions", WidgetBody("quota@acme.test")),
                HttpStatusCode.PaymentRequired, "quota_exceeded");
            Assert.Equal("Tenant has used 1000 of 1000 minutes this month.", problem.GetProperty("detail").GetString());
            await ApiAssert.Ok(await owner.PutJson("/v1/usage/settings", new { hard_stop = false }));
            await ApiAssert.Ok(await Widget().PostJson("/v1/sessions", WidgetBody("soft@acme.test")), HttpStatusCode.Created);

            await using var db = api.DbA();
            Assert.Equal(2, await db.AuditLog.CountAsync(a => a.Action == "usage.hard_stop_changed"));
        }
        finally
        {
            await using var ops = api.Db.CreateDb(DemoAgent.IntegrationTests.Database.Roles.Ops, tenant: null);
            await ops.UsageMonthly.Where(u => u.TenantId == api.TenantA).ExecuteDeleteAsync();
            await ops.Tenants.Where(t => t.Id == api.TenantA).ExecuteUpdateAsync(t => t.SetProperty(x => x.HardStopAtAllowance, false));
        }
    }
}
