using System.Globalization;
using System.Net;
using System.Text.Json;
using DemoAgent.Core.Api.Seed;
using R = DemoAgent.Core.Api.Auth.Roles;

namespace DemoAgent.IntegrationTests.Api;

/// <summary>GET /v1/usage/current, the monthly CSV export and their roles (task 3.5, ADR 0027).</summary>
[Collection(ApiTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class UsageApiTests(ApiFixture api)
{
    private static readonly Uri Current = new("/v1/usage/current", UriKind.Relative);

    private static Uri Export(string month) => new($"/v1/usage/export?month={month}", UriKind.Relative);

    /// <summary>Inserts an ended session as superuser; <paramref name="metered"/> sets metered_at.</summary>
    private Task<int> InsertSessionAsync(Guid tenant, Guid app, Guid persona, Guid map, DateTimeOffset ended, int duration, decimal cost,
        bool metered, string channel = "widget") =>
        api.Db.ScalarAsync<int>(string.Create(CultureInfo.InvariantCulture, $"""
            INSERT INTO core.sessions (id, tenant_id, app_id, persona_id, map_version_id, channel, status, region, started_at,
                                       ended_at, end_reason, duration_s, cost_usd, metered_at)
            VALUES ('{Guid.CreateVersion7()}', '{tenant}', '{app}', '{persona}', '{map}', '{channel}', 'completed', 'in',
                    '{ended.AddSeconds(-duration):O}', '{ended:O}', 'buyer_done', {duration}, {cost}, {(metered ? "now()" : "NULL")})
            RETURNING 1
            """));

    [Fact]
    public async Task Current_usage_shows_minutes_allowance_percent_and_alert_state()
    {
        var month = DateTimeOffset.UtcNow.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        await api.Db.ScalarAsync<int>($"""
            INSERT INTO core.usage_monthly (tenant_id, month, minutes, sessions, cost_usd, alert_80_sent_at)
            VALUES ('{api.TenantB}', '{month}-01', 250, 12, 3.5, now())
            ON CONFLICT (tenant_id, month) DO UPDATE SET minutes = 250, sessions = 12, cost_usd = 3.5, alert_80_sent_at = now()
            RETURNING 1
            """);

        // Tenant B is on the starter plan with no own allowance: 300 minutes.
        var usage = await ApiAssert.Ok(await api.Client(R.Viewer, api.TenantB).GetAsync(Current));
        Assert.Equal(month, usage.GetProperty("month").GetString());
        Assert.Equal(("starter", 250m, 300, 83, "warning"), (usage.GetProperty("plan").GetString(), usage.GetProperty("minutes_used").GetDecimal(),
            usage.GetProperty("allowance").GetInt32(), usage.GetProperty("pct").GetInt32(), usage.GetProperty("alert_level").GetString()));
        Assert.Equal((12, false, false), (usage.GetProperty("sessions").GetInt32(), usage.GetProperty("hard_stop").GetBoolean(),
            usage.GetProperty("blocked").GetBoolean()));
        Assert.Equal(JsonValueKind.String, usage.GetProperty("alert_80_sent_at").ValueKind);
        // Nulls are omitted from API responses.
        Assert.False(usage.TryGetProperty("alert_100_sent_at", out var reached) && reached.ValueKind != JsonValueKind.Null);

        // Another tenant never sees B's row (RLS); unauthenticated callers get 401.
        var a = await ApiAssert.Ok(await api.Client(R.Viewer).GetAsync(Current));
        Assert.Equal(1000, a.GetProperty("allowance").GetInt32());
        Assert.NotEqual(250m, a.GetProperty("minutes_used").GetDecimal());
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.Anonymous().GetAsync(Current)).StatusCode);
    }

    [Fact]
    public async Task Export_lists_the_months_metered_sessions_as_formula_safe_csv_without_visitor_data()
    {
        var app = Guid.CreateVersion7();
        await api.Db.ScalarAsync<int>($"""
            INSERT INTO core.target_apps (id, tenant_id, name, base_url, url_allowlist, login_method, credential_ref)
            VALUES ('{app}', '{api.TenantB}', '=HYPERLINK("https://evil.test","x"), app', 'https://b.test', ARRAY['https://b.test/**'],
                    'none', 'b/none')
            RETURNING 1
            """);
        var map = Guid.CreateVersion7();
        await api.Db.ScalarAsync<int>($"""
            INSERT INTO core.product_maps (id, tenant_id, app_id, version, status, source)
            VALUES ('{map}', '{api.TenantB}', '{app}', 1, 'draft', 'manual') RETURNING 1
            """);
        var feb = new DateTimeOffset(2025, 2, 10, 9, 0, 0, TimeSpan.Zero);
        await InsertSessionAsync(api.TenantB, app, api.PersonaB, map, feb, 61, 0.25m, metered: true);
        await InsertSessionAsync(api.TenantB, api.AppB, api.PersonaB, map, feb.AddDays(5), 600, 1m, metered: true, channel: "meeting");
        await InsertSessionAsync(api.TenantB, api.AppB, api.PersonaB, map, feb.AddDays(6), 600, 1m, metered: false);
        await InsertSessionAsync(api.TenantB, api.AppB, api.PersonaB, map, new DateTimeOffset(2025, 3, 1, 0, 0, 0, TimeSpan.Zero), 60, 0m,
            metered: true);
        var personaA = await api.Db.ScalarAsync<Guid>($"SELECT id FROM core.personas WHERE tenant_id = '{api.TenantA}' LIMIT 1");
        var mapA = await api.Db.ScalarAsync<Guid>($"SELECT id FROM core.product_maps WHERE tenant_id = '{api.TenantA}' LIMIT 1");
        await InsertSessionAsync(api.TenantA, DevSeeder.FixtureAppId, personaA, mapA, feb, 60, 0m, metered: true);

        var response = await api.Client(R.Admin, api.TenantB).GetAsync(Export("2025-02"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/csv", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("usage-2025-02.csv", response.Content.Headers.ContentDisposition?.FileNameStar ?? response.Content.Headers.ContentDisposition?.FileName);
        var lines = (await response.Content.ReadAsStringAsync()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal("month,session_id,app_id,app_name,channel,status,end_reason,started_at,ended_at,duration_s,billed_minutes,cost_usd",
            lines[0]);
        Assert.Equal(3, lines.Length);
        Assert.Contains("\"'=HYPERLINK(\"\"https://evil.test\"\",\"\"x\"\"), app\"", lines[1], StringComparison.Ordinal);
        Assert.EndsWith(",widget,completed,buyer_done,2025-02-10T08:58:59Z,2025-02-10T09:00:00Z,61,2,0.2500", lines[1], StringComparison.Ordinal);
        Assert.EndsWith(",B App,meeting,completed,buyer_done,2025-02-15T08:50:00Z,2025-02-15T09:00:00Z,600,10,1.0000", lines[2],
            StringComparison.Ordinal);
        Assert.All(lines, l => Assert.DoesNotContain("@", l, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Export_is_for_admins_and_owners_and_validates_the_month()
    {
        await ApiAssert.Forbidden(await api.Client(R.Viewer).GetAsync(Export("2025-02")));
        await ApiAssert.Forbidden(await api.Client(R.Editor).GetAsync(Export("2025-02")));
        Assert.Equal(HttpStatusCode.OK, (await api.Client(R.Owner).GetAsync(Export("2025-02"))).StatusCode);
        foreach (var bad in new[] { "2025-13", "2025-1", "25-02", "2025-02-01", "" })
        {
            await ApiAssert.Invalid(await api.Client(R.Admin).GetAsync(Export(bad)), "month");
        }

        await ApiAssert.Invalid(await api.Client(R.Admin).GetAsync(new Uri("/v1/usage/export", UriKind.Relative)), "month");
        await ApiAssert.Invalid(await api.Client(R.Owner).PutJson("/v1/usage/settings", new { }), "hard_stop");
    }
}
