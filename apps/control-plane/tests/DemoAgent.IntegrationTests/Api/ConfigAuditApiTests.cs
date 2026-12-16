using System.Net;
using System.Net.Http.Json;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Core.Api.Seed;
using Microsoft.EntityFrameworkCore;
using R = DemoAgent.Core.Api.Auth.Roles;

namespace DemoAgent.IntegrationTests.Api;

/// <summary>Config-change audit log through the real pipeline and database (ADR 0045).</summary>
[Collection(ApiTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ConfigAuditApiTests(ApiFixture api)
{
    private async Task<List<AuditLogEntry>> AuditFor(Guid entityId)
    {
        await using var db = api.DbA();
        return await db.AuditLog.AsNoTracking().Where(a => a.EntityId == entityId).OrderBy(a => a.At).ThenBy(a => a.Id).ToListAsync();
    }

    private static string Text(AuditLogEntry e) => (e.Before?.RootElement.GetRawText() ?? "") + (e.After?.RootElement.GetRawText() ?? "");

    [Fact]
    public async Task Persona_create_update_delete_are_audited_with_actor_and_diff()
    {
        var admin = api.Client(R.Admin);
        var body = new { name = "Audit Ava", display_title = "Guide", voice = new { provider = "fake", api_key = "SECRET-VOICE-KEY" }, qualification_fields = Array.Empty<object>() };
        var created = await ApiAssert.Ok(await admin.PostJson("/v1/personas", body), HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        await ApiAssert.Ok(await admin.PutJson($"/v1/personas/{id}", body with { }));
        await ApiAssert.Ok(await admin.PutJson($"/v1/personas/{id}", new { name = "Audit Ava 2", display_title = "Guide", voice = body.voice, qualification_fields = Array.Empty<object>() }));
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync(new Uri($"/v1/personas/{id}", UriKind.Relative))).StatusCode);

        var entries = await AuditFor(id);
        Assert.Equal(["persona.created", "persona.updated", "persona.deleted"], entries.Select(e => e.Action));
        Assert.All(entries, e =>
        {
            Assert.Equal(DevSeeder.OwnerUserId, e.ActorUserId);
            Assert.Equal(api.TenantA, e.TenantId);
            Assert.Equal("persona", e.EntityType);
            Assert.DoesNotContain("SECRET-VOICE-KEY", Text(e), StringComparison.Ordinal);
        });
        var update = entries[1];
        Assert.Equal("Audit Ava", update.Before!.RootElement.GetProperty("name").GetString());
        Assert.Equal("Audit Ava 2", update.After!.RootElement.GetProperty("name").GetString());
        Assert.False(update.After.RootElement.TryGetProperty("display_title", out _));
    }

    [Fact]
    public async Task App_credentials_never_reach_the_audit_log()
    {
        var admin = api.Client(R.Admin);
        var app = await ApiAssert.Ok(await admin.PostJson("/v1/apps", AppApiTests.NewApp("Audit app")), HttpStatusCode.Created);
        var id = app.GetProperty("id").GetGuid();
        await ApiAssert.Ok(await admin.PutJson($"/v1/apps/{id}/credentials", new { username = "demo-user", password = "SECRET-PASSWORD-9" }),
            HttpStatusCode.NoContent);
        await using var db = api.DbA();
        var all = await db.AuditLog.AsNoTracking().Where(a => a.TenantId == api.TenantA).ToListAsync();
        Assert.DoesNotContain(all, e => Text(e).Contains("SECRET-PASSWORD-9", StringComparison.Ordinal));
        var mine = await AuditFor(id);
        Assert.Contains(mine, e => e.Action == "target_app.created");
        Assert.Contains(mine, e => e.Action == "app.credentials.set");
    }

    [Fact]
    public async Task Map_edits_are_summarised_by_page_key()
    {
        var app = (await ApiAssert.Ok(await api.Client(R.Admin).PostJson("/v1/apps", AppApiTests.NewApp("Audit map app")), HttpStatusCode.Created))
            .GetProperty("id").GetGuid();
        var editor = api.Client(R.Editor);
        object Page(string key, string title) => new { page_key = key, url_pattern = "/" + key, title, purpose = "p" };
        object Map(string notes, params object[] pages) => new { notes, pages, features = Array.Empty<object>() };

        using var create = new HttpRequestMessage(HttpMethod.Put, $"/v1/apps/{app}/maps/1")
        {
            Content = JsonContent.Create(Map("a", Page("home", "Home"), Page("old", "Old")), options: ApiAssert.Snake),
        };
        create.Headers.TryAddWithoutValidation("If-None-Match", "*");
        var created = await editor.SendAsync(create);
        var mapId = (await ApiAssert.Ok(created, HttpStatusCode.Created)).GetProperty("id").GetGuid();

        using var edit = new HttpRequestMessage(HttpMethod.Put, $"/v1/apps/{app}/maps/1")
        {
            Content = JsonContent.Create(Map("b", Page("home", "Home v2"), Page("billing", "Billing")), options: ApiAssert.Snake),
        };
        edit.Headers.TryAddWithoutValidation("If-Match", created.Headers.ETag!.Tag);
        var edited = await ApiAssert.Ok(await editor.SendAsync(edit));
        Assert.Equal(["billing", "home"], edited.GetProperty("pages").EnumerateArray().Select(p => p.GetProperty("page_key").GetString()));

        var entries = await AuditFor(mapId);
        Assert.Equal("product_map.created", entries[0].Action);
        var last = entries[^1];
        Assert.Equal("product_map.updated", last.Action);
        var after = last.After!.RootElement;
        Assert.Equal("b", after.GetProperty("notes").GetString());
        Assert.Equal("a", last.Before!.RootElement.GetProperty("notes").GetString());
        var pages = after.GetProperty("pages");
        Assert.Equal(["billing"], pages.GetProperty("added").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["old"], pages.GetProperty("removed").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["home"], pages.GetProperty("changed").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task Audit_log_stays_append_only_for_the_app_role()
    {
        var admin = api.Client(R.Admin);
        var created = await ApiAssert.Ok(await admin.PostJson("/v1/knowledge-sources", new { type = "url", uri = "https://docs.audit.test" }),
            HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        var entry = Assert.Single(await AuditFor(id));
        Assert.Equal("knowledge_source.created", entry.Action);
        await using var db = api.DbA();
        await Assert.ThrowsAnyAsync<Exception>(() => db.AuditLog.Where(a => a.Id == entry.Id).ExecuteDeleteAsync());
    }
}
