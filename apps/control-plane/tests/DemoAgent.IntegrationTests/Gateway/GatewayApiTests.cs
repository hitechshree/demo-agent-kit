extern alias gateway;

using System.Net;
using System.Net.Http.Headers;
using DemoAgent.Core.Api.Seed;
using DemoAgent.IntegrationTests.Api;
using R = DemoAgent.Core.Api.Auth.Roles;

namespace DemoAgent.IntegrationTests.Gateway;

[Collection(ApiTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class GatewayApiTests(ApiFixture api)
{
    private const string LinkToken = "AbCdEfGhIjKlMnOpQrStUvWxYz0123456789_-abcde";

    private static object WidgetBody(string email) => new
    {
        app_id = DevSeeder.FixtureAppId, channel = "widget", visitor = new { name = "Gw", email, company = "Acme" },
    };

    private static HttpRequestMessage WidgetPost(string key, string? origin, string email)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/sessions")
        {
            Content = JsonContent(WidgetBody(email)),
        };
        request.Headers.Add("X-Widget-Key", key);
        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        return request;
    }

    private static StringContent JsonContent(object body) =>
        new(System.Text.Json.JsonSerializer.Serialize(body, ApiAssert.Snake), System.Text.Encoding.UTF8, "application/json");

    [Fact]
    public async Task Widget_session_from_an_allowed_origin_is_readable_by_that_origin()
    {
        await using var gw = GatewayHost.Create(api);
        var response = await gw.CreateClient().SendAsync(WidgetPost(ApiFixture.WidgetKeyA, ApiFixture.OriginA, "gw1@acme.test"));
        await ApiAssert.Ok(response, HttpStatusCode.Created);
        Assert.Equal(ApiFixture.OriginA, response.Headers.GetValues("Access-Control-Allow-Origin").Single());
    }

    [Fact]
    public async Task Origin_not_allowed_for_the_key_is_rejected_and_unreadable()
    {
        await using var gw = GatewayHost.Create(api);
        var response = await gw.CreateClient().SendAsync(WidgetPost(ApiFixture.WidgetKeyA, "https://evil.test", "gw2@acme.test"));
        await ApiAssert.Forbidden(response);
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task Widget_calls_need_an_origin_and_a_well_formed_key()
    {
        await using var gw = GatewayHost.Create(api);
        var client = gw.CreateClient();
        await ApiAssert.Forbidden(await client.SendAsync(WidgetPost(ApiFixture.WidgetKeyA, null, "gw3@acme.test")));
        await ApiAssert.Forbidden(await client.SendAsync(WidgetPost(ApiFixture.WidgetKeyA, "https://www.tenant-a.test/page", "gw3@acme.test")));
        await ApiAssert.Problem(await client.SendAsync(WidgetPost("sk_live_secretsecretsecret", ApiFixture.OriginA, "gw3@acme.test")),
            HttpStatusCode.Unauthorized, "unauthorized");
    }

    [Theory]
    [InlineData("/v1/sessions/")]
    [InlineData("/V1/Sessions")]
    public async Task Session_path_variants_get_the_same_checks_and_limits(string path)
    {
        await using var gw = GatewayHost.Create(api, new Dictionary<string, string?> { ["WIDGET_RATE_LIMIT_PER_HOUR"] = "1" });
        var client = gw.CreateClient();
        HttpRequestMessage Post(string origin, string email)
        {
            var request = WidgetPost(ApiFixture.WidgetKeyA, origin, email);
            request.RequestUri = new Uri(path, UriKind.Relative);
            return request;
        }

        await ApiAssert.Forbidden(await client.SendAsync(Post("https://www.tenant-a.test/x", "pv@acme.test")));
        var first = await client.SendAsync(Post(ApiFixture.OriginA, "pv1@acme.test"));
        Assert.NotEqual(HttpStatusCode.TooManyRequests, first.StatusCode);
        await ApiAssert.Problem(await client.SendAsync(Post(ApiFixture.OriginA, "pv2@acme.test")),
            HttpStatusCode.TooManyRequests, "rate_limited");
    }

    [Fact]
    public async Task Errors_from_core_are_not_readable_cross_origin()
    {
        await using var gw = GatewayHost.Create(api);
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/sessions") { Content = JsonContent(new { channel = "widget" }) };
        request.Headers.Add("X-Widget-Key", ApiFixture.WidgetKeyA);
        request.Headers.Add("Origin", ApiFixture.OriginA);
        var response = await gw.CreateClient().SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task Every_client_is_limited_before_authentication()
    {
        await using var gw = GatewayHost.Create(api, new Dictionary<string, string?> { ["CLIENT_RATE_LIMIT_PER_MINUTE"] = "2" });
        var client = gw.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(new Uri("/v1/apps", UriKind.Relative))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(new Uri("/stage/a", UriKind.Relative))).StatusCode);
        await ApiAssert.Problem(await client.GetAsync(new Uri("/stage/a", UriKind.Relative)), HttpStatusCode.TooManyRequests, "rate_limited");
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(new Uri("/health/live", UriKind.Relative))).StatusCode);
    }

    [Fact]
    public async Task Preflight_allows_the_widget_headers()
    {
        await using var gw = GatewayHost.Create(api);
        var request = new HttpRequestMessage(HttpMethod.Options, "/v1/sessions");
        request.Headers.Add("Origin", ApiFixture.OriginA);
        request.Headers.Add("Access-Control-Request-Method", "POST");
        request.Headers.Add("Access-Control-Request-Headers", "content-type, x-widget-key");
        var response = await gw.CreateClient().SendAsync(request);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(ApiFixture.OriginA, response.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Contains("x-widget-key", response.Headers.GetValues("Access-Control-Allow-Headers").Single(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Session_creation_is_rate_limited_per_client()
    {
        await using var gw = GatewayHost.Create(api, new Dictionary<string, string?> { ["WIDGET_RATE_LIMIT_PER_HOUR"] = "2" });
        var client = gw.CreateClient();
        await ApiAssert.Ok(await client.SendAsync(WidgetPost(ApiFixture.WidgetKeyA, ApiFixture.OriginA, "gw4@acme.test")), HttpStatusCode.Created);
        await ApiAssert.Ok(await client.SendAsync(WidgetPost(ApiFixture.WidgetKeyA, ApiFixture.OriginA, "gw5@acme.test")), HttpStatusCode.Created);
        var limited = await client.SendAsync(WidgetPost(ApiFixture.WidgetKeyA, ApiFixture.OriginA, "gw6@acme.test"));
        await ApiAssert.Problem(limited, HttpStatusCode.TooManyRequests, "rate_limited");
        Assert.True(limited.Headers.RetryAfter?.Delta > TimeSpan.FromMinutes(50));
        Assert.Equal(ApiFixture.OriginA, limited.Headers.GetValues("Access-Control-Allow-Origin").Single());
    }

    [Fact]
    public async Task Admin_routes_need_a_token_with_a_tenant()
    {
        await using var gw = GatewayHost.Create(api);
        var client = gw.CreateClient();
        await ApiAssert.Problem(await client.GetAsync(new Uri("/v1/personas", UriKind.Relative)), HttpStatusCode.Unauthorized, "unauthorized");

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            ApiFixture.Token(R.Viewer, api.TenantA, includeTenant: false));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(new Uri("/v1/personas", UriKind.Relative))).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(new Uri("/v1/meetings/x", UriKind.Relative))).StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFixture.Token(R.Viewer, api.TenantA));
        var personas = await ApiAssert.Ok(await client.GetAsync(new Uri("/v1/personas", UriKind.Relative)));
        Assert.True(personas.GetArrayLength() > 0);
    }

    [Fact]
    public async Task Admin_calls_are_rate_limited_per_user()
    {
        await using var gw = GatewayHost.Create(api, new Dictionary<string, string?> { ["ADMIN_RATE_LIMIT_PER_MINUTE"] = "2" });
        HttpClient As(string subject)
        {
            var c = gw.CreateClient();
            c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFixture.Token(R.Viewer, api.TenantA, subject));
            return c;
        }

        var alice = As("alice");
        await ApiAssert.Ok(await alice.GetAsync(new Uri("/v1/personas", UriKind.Relative)));
        await ApiAssert.Ok(await alice.GetAsync(new Uri("/v1/apps", UriKind.Relative)));
        await ApiAssert.Problem(await alice.GetAsync(new Uri("/v1/personas", UriKind.Relative)), HttpStatusCode.TooManyRequests, "rate_limited");
        await ApiAssert.Ok(await As("bob").GetAsync(new Uri("/v1/personas", UriKind.Relative)));
    }

    [Fact]
    public async Task Webhooks_go_to_their_service_and_are_limited_per_provider()
    {
        await using var gw = GatewayHost.Create(api, new Dictionary<string, string?>
        {
            ["WEBHOOK_RATE_LIMIT_PER_SECOND"] = "1",
            ["WEBHOOK_UNSIGNED_RATE_LIMIT_PER_SECOND"] = "1",
        });
        var client = gw.CreateClient();
        var meeting = await client.PostAsync(new Uri("/v1/hooks/meeting-provider", UriKind.Relative), new StringContent("{}"));
        Assert.Equal("meetings", meeting.Headers.GetValues("X-Upstream").Single());
        var slack = await client.PostAsync(new Uri("/v1/hooks/slack", UriKind.Relative), new StringContent("{}"));
        Assert.Equal("integrations", slack.Headers.GetValues("X-Upstream").Single());

        // ADR 0046: calls without the provider's signature headers share a small "unsigned" bucket ...
        await ApiAssert.Problem(await client.PostAsync(new Uri("/v1/hooks/slack", UriKind.Relative), new StringContent("{}")),
            HttpStatusCode.TooManyRequests, "rate_limited");

        // ... so they cannot use up the provider bucket that signed calls are charged to.
        HttpRequestMessage Signed()
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/v1/hooks/slack") { Content = new StringContent("{}") };
            request.Headers.Add("X-Slack-Signature", "v0=" + new string('a', 64));
            request.Headers.Add("X-Slack-Request-Timestamp", "1766400000");
            return request;
        }

        Assert.Equal("integrations", (await client.SendAsync(Signed())).Headers.GetValues("X-Upstream").Single());
        await ApiAssert.Problem(await client.SendAsync(Signed()), HttpStatusCode.TooManyRequests, "rate_limited");

        // Unknown provider names share one bucket, so they cannot mint keys or starve a known provider.
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync(new Uri("/v1/hooks/made-up-1", UriKind.Relative), new StringContent("{}"))).StatusCode);
        await ApiAssert.Problem(await client.PostAsync(new Uri("/v1/hooks/made-up-2", UriKind.Relative), new StringContent("{}")),
            HttpStatusCode.TooManyRequests, "rate_limited");
    }

    [Fact]
    public async Task Widget_meeting_join_and_slack_commands_reach_meetings_anonymously_with_limits()
    {
        await using var gw = GatewayHost.Create(api, new Dictionary<string, string?> { ["WIDGET_MEETING_RATE_LIMIT_PER_DAY"] = "1" });
        var client = gw.CreateClient();
        HttpRequestMessage Join(string? origin)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/v1/meetings/bots") { Content = JsonContent(new { meeting_url = "x" }) };
            request.Headers.Add("X-Widget-Key", ApiFixture.WidgetKeyA);
            if (origin is not null)
            {
                request.Headers.Add("Origin", origin);
            }

            return request;
        }

        await ApiAssert.Forbidden(await client.SendAsync(Join(null)));
        var joined = await client.SendAsync(Join(ApiFixture.OriginA));
        Assert.Equal("meetings", joined.Headers.GetValues("X-Upstream").Single());
        Assert.Equal(ApiFixture.OriginA, joined.Headers.GetValues("Access-Control-Allow-Origin").Single());
        var limited = await client.SendAsync(Join(ApiFixture.OriginA));
        await ApiAssert.Problem(limited, HttpStatusCode.TooManyRequests, "rate_limited");
        Assert.Equal(ApiFixture.OriginA, limited.Headers.GetValues("Access-Control-Allow-Origin").Single());

        // Without the widget key the meetings route still needs a signed-in user.
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.PostAsync(new Uri("/v1/meetings/bots", UriKind.Relative), JsonContent(new { meeting_url = "x" }))).StatusCode);

        var slack = await client.PostAsync(new Uri("/v1/hooks/slack/commands", UriKind.Relative), new StringContent("text=help"));
        Assert.Equal("meetings", slack.Headers.GetValues("X-Upstream").Single());
    }

    [Fact]
    public async Task Stage_and_widget_assets_are_proxied_anonymously()
    {
        await using var gw = GatewayHost.Create(api);
        var client = gw.CreateClient();
        Assert.Equal("stage /stage/index.html", await client.GetStringAsync(new Uri("/stage/index.html", UriKind.Relative)));
        Assert.Equal("stage /widget/v1/widget.js", await client.GetStringAsync(new Uri("/widget/v1/widget.js", UriKind.Relative)));
    }

    [Fact]
    public async Task Client_supplied_forwarded_for_is_not_passed_on()
    {
        await using var gw = GatewayHost.Create(api);
        var request = new HttpRequestMessage(HttpMethod.Get, "/stage/index.html");
        request.Headers.Add("X-Forwarded-For", "203.0.113.99");
        var response = await gw.CreateClient().SendAsync(request);
        var seen = response.Headers.TryGetValues("X-Seen-Forwarded-For", out var values) ? string.Join(",", values) : "";
        Assert.Equal("192.0.2.1", seen);
    }

    [Fact]
    public async Task Link_page_opens_the_widget_without_leaking_the_token()
    {
        await using var gw = GatewayHost.Create(api);
        var response = await gw.CreateClient().GetAsync(new Uri($"/d/acme-co/{LinkToken}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains($"data-link-token=\"{LinkToken}\"", html, StringComparison.Ordinal);
        Assert.Contains("/widget/v1/widget.js", html, StringComparison.Ordinal);
        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Contains("frame-ancestors 'none'", response.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/d/acme-co/short")]
    [InlineData("/d/Acme_Co/AbCdEfGhIjKlMnOpQrStUvWxYz0123456789_-abcde")]
    [InlineData("/d/acme-co/AbCdEfGhIjKlMnOpQrStUvWxYz0123456789_-abc%22")]
    public async Task Malformed_links_are_404(string path)
    {
        await using var gw = GatewayHost.Create(api);
        var response = await gw.CreateClient().GetAsync(new Uri(path, UriKind.Relative));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.DoesNotContain("data-link-token", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Health_is_anonymous()
    {
        await using var gw = GatewayHost.Create(api);
        Assert.Equal(HttpStatusCode.OK, (await gw.CreateClient().GetAsync(new Uri("/health/ready", UriKind.Relative))).StatusCode);
    }

    [Theory]
    [InlineData("REDIS_URL")]
    [InlineData("IP_HASH_KEY")]
    [InlineData("GATEWAY_TRUSTED_PROXIES")]
    public void Production_refuses_to_start_without_shared_state(string missing)
    {
        var settings = new Dictionary<string, string?>
        {
            ["DEPLOYMENT_ENVIRONMENT"] = "prod", ["REDIS_URL"] = "redis://redis.invalid:6379/0", ["IP_HASH_KEY"] = "k",
            ["GATEWAY_TRUSTED_PROXIES"] = "none", ["OIDC_AUTHORITY"] = "https://idp.test", [missing] = "",
        };
        using var gw = GatewayHost.Create(api, settings);
        Assert.Throws<InvalidOperationException>(() => gw.CreateClient());
    }
}
