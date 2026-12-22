using System.Net;
using System.Text.Json;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Core.Api.Seed;
using Microsoft.EntityFrameworkCore;
using R = DemoAgent.Core.Api.Auth.Roles;

namespace DemoAgent.IntegrationTests.Api;

/// <summary>Leads list and tenant settings (task 3.2, ADR 0033).</summary>
[Collection(ApiTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class LeadSettingsApiTests(ApiFixture api)
{
    private async Task<(Guid Visitor, Guid LatestSession)> SeedLeadAsync(string name, string company, params string[] scores)
    {
        await using var db = api.DbA();
        var visitor = new Visitor
        {
            Id = Guid.CreateVersion7(), TenantId = api.TenantA, Name = name, Email = $"{Guid.NewGuid():N}@lead.test",
            Company = company, Role = "VP Sales", LastSeenAt = DateTimeOffset.UtcNow,
        };
        db.Visitors.Add(visitor);
        await db.SaveChangesAsync();
        var latest = Guid.Empty;
        for (var i = 0; i < scores.Length; i++)
        {
            var session = new Session
            {
                Id = Guid.CreateVersion7(), TenantId = api.TenantA, AppId = DevSeeder.FixtureAppId, PersonaId = DevSeeder.AvaPersonaId,
                MapVersionId = DevSeeder.FixtureMapId, VisitorId = visitor.Id, Channel = "widget", Status = "completed", Region = "in",
                RequestedAt = DateTimeOffset.UtcNow.AddMinutes(i),
            };
            db.Sessions.Add(session);
            await db.SaveChangesAsync();
            db.Briefs.Add(new Brief
            {
                Id = Guid.CreateVersion7(), TenantId = api.TenantA, SessionId = session.Id, LeadScore = scores[i],
                Body = JsonDocument.Parse($$"""{"next_step":"step {{i}}"}"""), Model = "fake", PromptVersion = "v1",
                CreatedAt = DateTimeOffset.UtcNow.AddMinutes(i),
            });
            await db.SaveChangesAsync();
            latest = session.Id;
        }

        return (visitor.Id, latest);
    }

    [Fact]
    public async Task Leads_list_visitors_with_latest_brief_and_filter_by_latest_score()
    {
        var company = "LeadCo " + Guid.NewGuid().ToString("N")[..6];
        var (visitor, latest) = await SeedLeadAsync("Lena Lead", company, "cold", "hot");
        await SeedLeadAsync("Warren Warm", company, "warm");

        var viewer = api.Client(R.Viewer);
        var all = await ApiAssert.Ok(await viewer.GetAsync(new Uri($"/v1/leads?q={Uri.EscapeDataString(company)}", UriKind.Relative)));
        Assert.Equal(2, all.GetArrayLength());
        var lena = all.EnumerateArray().Single(l => l.GetProperty("visitor_id").GetGuid() == visitor);
        Assert.Equal(2, lena.GetProperty("sessions_count").GetInt32());
        Assert.Equal("hot", lena.GetProperty("lead_score").GetString());
        Assert.Equal("step 1", lena.GetProperty("next_step").GetString());
        Assert.Equal(latest, lena.GetProperty("latest_session_id").GetGuid());

        var hot = await ApiAssert.Ok(await viewer.GetAsync(new Uri($"/v1/leads?score=hot&q={Uri.EscapeDataString(company)}", UriKind.Relative)));
        Assert.Equal([visitor], hot.EnumerateArray().Select(l => l.GetProperty("visitor_id").GetGuid()));
        var cold = await ApiAssert.Ok(await viewer.GetAsync(new Uri($"/v1/leads?score=cold&q={Uri.EscapeDataString(company)}", UriKind.Relative)));
        Assert.Equal(0, cold.GetArrayLength());
    }

    [Fact]
    public async Task Leads_are_validated_and_tenant_scoped()
    {
        await ApiAssert.Invalid(await api.Client(R.Viewer).GetAsync(new Uri("/v1/leads?score=lukewarm", UriKind.Relative)), "score");
        await ApiAssert.Invalid(await api.Client(R.Viewer).GetAsync(new Uri("/v1/leads?limit=500", UriKind.Relative)), "limit");
        var company = "Hidden " + Guid.NewGuid().ToString("N")[..6];
        await SeedLeadAsync("Tenant A only", company, "hot");
        var other = await ApiAssert.Ok(await api.Client(R.Viewer, api.TenantB).GetAsync(
            new Uri($"/v1/leads?q={Uri.EscapeDataString(company)}", UriKind.Relative)));
        Assert.Equal(0, other.GetArrayLength());
    }

    [Fact]
    public async Task Admin_reads_and_updates_tenant_settings_with_an_audit_row()
    {
        var admin = api.Client(R.Admin, api.TenantB);
        var settings = await ApiAssert.Ok(await admin.GetAsync(new Uri("/v1/settings/tenant", UriKind.Relative)));
        Assert.Equal("Tenant B", settings.GetProperty("name").GetString());
        Assert.Equal(ApiFixture.WidgetKeyB, settings.GetProperty("widget_key").GetString());
        // No own allowance: the starter plan's 300 minutes (ADR 0027).
        Assert.Equal(300, settings.GetProperty("monthly_minutes_allowance").GetInt32());

        var updated = await ApiAssert.Ok(await admin.PutJson("/v1/settings/tenant", new
        {
            name = "Tenant B", allowed_widget_origins = new[] { "https://b.test", "https://www.b.test", "https://b.test" },
            recording_enabled = false, meeting_recording_enabled = true,
        }));
        Assert.Equal(["https://b.test", "https://www.b.test"], updated.GetProperty("allowed_widget_origins").EnumerateArray().Select(o => o.GetString()));
        Assert.False(updated.GetProperty("recording_enabled").GetBoolean());

        await using (var db = api.Db.CreateDb(DemoAgent.IntegrationTests.Database.Roles.App, api.TenantB))
        {
            Assert.True(await db.AuditLog.AnyAsync(a => a.Action == "tenant.settings.update" && a.EntityId == api.TenantB));
        }

        await ApiAssert.Ok(await admin.PutJson("/v1/settings/tenant", new
        {
            name = "Tenant B", allowed_widget_origins = new[] { "https://b.test" }, recording_enabled = true, meeting_recording_enabled = false,
        }));
    }

    [Fact]
    public async Task Settings_are_admin_only_and_validated()
    {
        await ApiAssert.Forbidden(await api.Client(R.Editor).GetAsync(new Uri("/v1/settings/tenant", UriKind.Relative)));
        var admin = api.Client(R.Admin, api.TenantB);
        await ApiAssert.Invalid(await admin.PutJson("/v1/settings/tenant", new
        {
            name = "Tenant B", allowed_widget_origins = new[] { "https://b.test/path" }, recording_enabled = true, meeting_recording_enabled = false,
        }), "allowed_widget_origins[0]");
        await ApiAssert.Invalid(await admin.PutJson("/v1/settings/tenant", new
        {
            name = "", allowed_widget_origins = Array.Empty<string>(), recording_enabled = true, meeting_recording_enabled = false,
        }), "name");
    }
}
