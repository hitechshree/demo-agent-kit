using System.Net;
using DemoAgent.Core.Api.Seed;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.IntegrationTests.Api;

/// <summary>Concurrent-session limits of 03-api.md section 2, enforced by Core.Api (ADR 0013).</summary>
[Collection(ApiTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ConcurrencyApiTests(ApiFixture api)
{
    private async Task CloseOpenSessionsAsync()
    {
        await using var ops = api.Db.CreateDb(DemoAgent.IntegrationTests.Database.Roles.Ops, tenant: null);
        await ops.Sessions.Where(s => s.Status == "requested" || s.Status == "assigned" || s.Status == "live" || s.Status == "ending")
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "completed"));
    }

    private static HttpClient Widget(HttpClient client)
    {
        client.DefaultRequestHeaders.Add("X-Widget-Key", ApiFixture.WidgetKeyA);
        client.DefaultRequestHeaders.Add("Origin", ApiFixture.OriginA);
        return client;
    }

    private static object Body(string email) => new
    {
        app_id = DevSeeder.FixtureAppId, channel = "widget", visitor = new { email },
    };

    [Fact]
    public async Task Tenant_plan_limit_caps_open_sessions()
    {
        await CloseOpenSessionsAsync();
        await using var limited = api.Factory.WithWebHostBuilder(w => w.UseSetting("PLAN_CONCURRENT_SESSIONS", "internal=2"));
        var client = Widget(limited.CreateClient());
        await ApiAssert.Ok(await client.PostJson("/v1/sessions", Body("t1@acme.test")), HttpStatusCode.Created);
        await ApiAssert.Ok(await client.PostJson("/v1/sessions", Body("t2@acme.test")), HttpStatusCode.Created);
        var third = await client.PostJson("/v1/sessions", Body("t3@acme.test"));
        await ApiAssert.Problem(third, HttpStatusCode.TooManyRequests, "rate_limited");
        Assert.NotNull(third.Headers.RetryAfter);

        await CloseOpenSessionsAsync();
        await ApiAssert.Ok(await client.PostJson("/v1/sessions", Body("t3@acme.test")), HttpStatusCode.Created);
        await CloseOpenSessionsAsync();
    }

    [Fact]
    public async Task Parallel_requests_cannot_overshoot_the_plan_limit()
    {
        await CloseOpenSessionsAsync();
        await using var limited = api.Factory.WithWebHostBuilder(w => w.UseSetting("PLAN_CONCURRENT_SESSIONS", "internal=2"));
        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(i =>
            Widget(limited.CreateClient()).PostJson("/v1/sessions", Body($"race{i}@acme.test"))));
        Assert.Equal(2, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.Equal(6, responses.Count(r => r.StatusCode == HttpStatusCode.TooManyRequests));
        await CloseOpenSessionsAsync();
    }

    [Fact]
    public async Task Visitors_without_an_email_are_counted_by_address()
    {
        await CloseOpenSessionsAsync();
        await using var limited = api.Factory.WithWebHostBuilder(w =>
        {
            w.UseSetting("VISITOR_CONCURRENT_SESSIONS", "1");
            w.UseSetting("IP_HASH_KEY", "concurrency-test-key");
            w.ConfigureTestServices(s => s.AddSingleton<IStartupFilter>(new ClientAddress()));
        });
        var client = Widget(limited.CreateClient());
        object anonymous = new { app_id = DevSeeder.FixtureAppId, channel = "widget" };
        await ApiAssert.Ok(await client.PostJson("/v1/sessions", anonymous), HttpStatusCode.Created);
        await ApiAssert.Problem(await client.PostJson("/v1/sessions", anonymous), HttpStatusCode.TooManyRequests, "rate_limited");
        await ApiAssert.Ok(await client.PostJson("/v1/sessions", Body("named@acme.test")), HttpStatusCode.Created);
        await CloseOpenSessionsAsync();
    }

    [Fact]
    public async Task Visitor_limit_caps_open_sessions_per_email()
    {
        await CloseOpenSessionsAsync();
        await using var limited = api.Factory.WithWebHostBuilder(w => w.UseSetting("VISITOR_CONCURRENT_SESSIONS", "1"));
        var client = Widget(limited.CreateClient());
        await ApiAssert.Ok(await client.PostJson("/v1/sessions", Body("same@acme.test")), HttpStatusCode.Created);
        await ApiAssert.Problem(await client.PostJson("/v1/sessions", Body("SAME@acme.test")), HttpStatusCode.TooManyRequests, "rate_limited");
        await ApiAssert.Ok(await client.PostJson("/v1/sessions", Body("other@acme.test")), HttpStatusCode.Created);
        await CloseOpenSessionsAsync();
    }
}
