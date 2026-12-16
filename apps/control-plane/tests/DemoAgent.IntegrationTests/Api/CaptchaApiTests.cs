using System.Net;
using DemoAgent.Core.Api.Seed;
using DemoAgent.Core.Api.Sessions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DemoAgent.IntegrationTests.Api;

/// <summary>Widget CAPTCHA after N sessions per address hash per hour (TASK 3.6, ADR 0028).</summary>
[Collection(ApiTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class CaptchaApiTests(ApiFixture api)
{
    private async Task CloseOpenSessionsAsync()
    {
        await using var ops = api.Db.CreateDb(DemoAgent.IntegrationTests.Database.Roles.Ops, tenant: null);
        await ops.Sessions.Where(s => s.Status == "requested" || s.Status == "assigned" || s.Status == "live" || s.Status == "ending")
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "completed"));
    }

    private Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Factory(string hashKey, string perHour) =>
        api.Factory.WithWebHostBuilder(w =>
        {
            w.UseSetting("IP_HASH_KEY", hashKey);
            w.UseSetting("CAPTCHA_SESSIONS_PER_HOUR", perHour);
            w.UseSetting("VISITOR_CONCURRENT_SESSIONS", "50");
            w.ConfigureTestServices(s => s.AddSingleton<IStartupFilter>(new ClientAddress("198.51.100.7")));
        });

    private static HttpClient Widget(HttpClient client, string? captcha = null)
    {
        client.DefaultRequestHeaders.Add("X-Widget-Key", ApiFixture.WidgetKeyA);
        client.DefaultRequestHeaders.Add("Origin", ApiFixture.OriginA);
        if (captcha is not null)
        {
            client.DefaultRequestHeaders.Add(CaptchaPolicy.TokenHeader, captcha);
        }

        return client;
    }

    private static readonly object Anonymous = new { app_id = DevSeeder.FixtureAppId, channel = "widget" };

    [Fact]
    public async Task Third_widget_session_from_one_address_needs_a_valid_captcha()
    {
        await CloseOpenSessionsAsync();
        await using var app = Factory("captcha-test-key-" + Guid.NewGuid().ToString("N"), "2");
        var plain = Widget(app.CreateClient());
        for (var i = 0; i < 2; i++)
        {
            await ApiAssert.Ok(await plain.PostJson("/v1/sessions", Anonymous), HttpStatusCode.Created);
            await CloseOpenSessionsAsync();
        }

        var challenge = await ApiAssert.Problem(await plain.PostJson("/v1/sessions", Anonymous), HttpStatusCode.TooManyRequests,
            "captcha_required");
        Assert.Equal("fake", challenge.GetProperty("captcha").GetProperty("provider").GetString());
        Assert.Equal(FakeCaptchaVerifier.FakeSiteKey, challenge.GetProperty("captcha").GetProperty("site_key").GetString());
        await ApiAssert.Problem(await Widget(app.CreateClient(), "wrong-token").PostJson("/v1/sessions", Anonymous),
            HttpStatusCode.TooManyRequests, "captcha_required");
        await ApiAssert.Ok(await Widget(app.CreateClient(), FakeCaptchaVerifier.PassToken).PostJson("/v1/sessions", Anonymous),
            HttpStatusCode.Created);
        await CloseOpenSessionsAsync();
    }

    [Fact]
    public async Task Zero_disables_the_captcha_rule()
    {
        await CloseOpenSessionsAsync();
        await using var app = Factory("captcha-off-key-" + Guid.NewGuid().ToString("N"), "0");
        var plain = Widget(app.CreateClient());
        for (var i = 0; i < 4; i++)
        {
            await ApiAssert.Ok(await plain.PostJson("/v1/sessions", Anonymous), HttpStatusCode.Created);
            await CloseOpenSessionsAsync();
        }
    }
}
