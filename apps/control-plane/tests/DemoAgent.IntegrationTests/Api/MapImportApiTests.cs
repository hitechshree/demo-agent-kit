using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DemoAgent.Core.Api.Seed;
using Microsoft.EntityFrameworkCore;
using R = DemoAgent.Core.Api.Auth.Roles;

namespace DemoAgent.IntegrationTests.Api;

/// <summary>Import/export of the product map format v1 (ADR 0021, docs/runbooks/product-map-format.md).</summary>
[Collection(ApiTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class MapImportApiTests(ApiFixture api)
{
    private static Uri Export(Guid app, int version) => new($"/v1/apps/{app}/maps/{version}/export", UriKind.Relative);

    private static string ImportUrl(Guid app) => $"/v1/apps/{app}/maps/import";

    private async Task<Guid> NewAppAsync()
    {
        var created = await ApiAssert.Ok(await api.Client(R.Admin).PostJson("/v1/apps", AppApiTests.NewApp("Import app")),
            HttpStatusCode.Created);
        return created.GetProperty("id").GetGuid();
    }

    private static Task<HttpResponseMessage> PostRaw(HttpClient client, string url, string json) =>
        client.PostAsync(new Uri(url, UriKind.Relative), new StringContent(json, Encoding.UTF8, "application/json"));

    private async Task<JsonObject> ExportAsync(Guid app, int version, string role = R.Viewer) =>
        JsonNode.Parse((await ApiAssert.Ok(await api.Client(role).GetAsync(Export(app, version)))).GetRawText())!.AsObject();

    private static readonly string[] SeedPlaybookKeys =
        ["customers.activity", "customers.search", "dashboard.tour", "invoice.create", "reports.by_rep"];

    private static readonly string[] SeedRuleReasons =
        ["Never delete the demo account.", "Billing settings are off limits.", "No destructive HTTP requests."];

    /// <summary>
    /// The fixture app's v1 export limited to the seed's playbooks and rules: other test classes in this collection add
    /// playbooks and rules to the fixture app.
    /// </summary>
    private async Task<JsonObject> SeedExportAsync()
    {
        var doc = await ExportAsync(DevSeeder.FixtureAppId, 1);
        Keep(doc["playbooks"]!.AsArray(), p => SeedPlaybookKeys.Contains(p["key"]!.GetValue<string>()));
        Keep(doc["forbidden_rules"]!.AsArray(), r => SeedRuleReasons.Contains(r["reason"]!.GetValue<string>()));
        return doc;
    }

    private static void Keep(JsonArray items, Func<JsonNode, bool> keep)
    {
        foreach (var item in items.Where(i => !keep(i!)).ToList())
        {
            items.Remove(item);
        }
    }

    private static JsonObject Minimal(string pageKey = "home") => new()
    {
        ["format_version"] = 1,
        ["pages"] = new JsonArray(new JsonObject { ["page_key"] = pageKey, ["url_pattern"] = "/", ["title"] = "Home" }),
    };

    [Fact]
    public async Task Export_then_import_round_trips_map_rules_and_playbooks()
    {
        var exported = await SeedExportAsync();
        Assert.Equal(1, exported["format_version"]!.GetValue<int>());
        Assert.Equal("Dashboard", exported["home_marker"]!.GetValue<string>());
        Assert.Equal("http://fixture-app:4000/login**", exported["login_url_globs"]![0]!.GetValue<string>());
        Assert.Equal(5, exported["playbooks"]!.AsArray().Count);
        Assert.Equal(3, exported["forbidden_rules"]!.AsArray().Count);

        var app = await NewAppAsync();
        var response = await PostRaw(api.Client(R.Admin), ImportUrl(app), exported.ToJsonString());
        var body = await ApiAssert.Ok(response, HttpStatusCode.Created);
        Assert.NotNull(response.Headers.ETag);
        var map = body.GetProperty("map");
        Assert.Equal(1, map.GetProperty("version").GetInt32());
        Assert.Equal("draft", map.GetProperty("status").GetString());
        Assert.Equal("import", map.GetProperty("source").GetString());
        var report = body.GetProperty("report");
        Assert.Equal(13, report.GetProperty("pages").GetInt32());
        Assert.Equal(5, report.GetProperty("playbooks_created").GetInt32());
        Assert.Equal(3, report.GetProperty("forbidden_rules_added").GetInt32());

        var again = await ExportAsync(app, 1);
        exported.Remove("app");
        again.Remove("app");
        Assert.True(JsonNode.DeepEquals(exported, again), $"Round trip differs:\n{exported}\n---\n{again}");

        await using var db = api.DbA();
        var playbooks = await db.Playbooks.Where(p => p.AppId == app).ToListAsync();
        Assert.All(playbooks, p => Assert.Equal("draft", p.Status));
        Assert.Equal(3, await db.AuditLog.CountAsync(a => a.Action == "forbidden_rule.create" && a.After != null
            && db.ForbiddenRules.Any(r => r.AppId == app && r.Id == a.EntityId)));
    }

    [Fact]
    public async Task Editor_reimport_of_the_same_app_creates_a_draft_and_leaves_playbooks_alone()
    {
        var exported = await SeedExportAsync();
        var body = await ApiAssert.Ok(await PostRaw(api.Client(R.Editor), ImportUrl(DevSeeder.FixtureAppId), exported.ToJsonString()),
            HttpStatusCode.Created);
        var report = body.GetProperty("report");
        Assert.Equal(5, report.GetProperty("playbooks_unchanged").GetInt32());
        Assert.Equal(0, report.GetProperty("forbidden_rules_added").GetInt32());
        Assert.Equal(3, report.GetProperty("forbidden_rules_existing").GetInt32());
        Assert.True(body.GetProperty("map").GetProperty("version").GetInt32() > 1);

        await using var db = api.DbA();
        Assert.Equal(5, await db.Playbooks.CountAsync(p => p.AppId == DevSeeder.FixtureAppId && p.Status == "published"
            && SeedPlaybookKeys.Contains(p.Key!)));
        Assert.Equal(1, (await db.ProductMaps.SingleAsync(m => m.AppId == DevSeeder.FixtureAppId && m.Status == "published")).Version);
    }

    [Fact]
    public async Task Changed_playbooks_are_updated_by_key_and_new_drafts_keep_login_hints()
    {
        var app = await NewAppAsync();
        var doc = await SeedExportAsync();
        doc.Remove("forbidden_rules");
        await ApiAssert.Ok(await PostRaw(api.Client(R.Editor), ImportUrl(app), doc.ToJsonString()), HttpStatusCode.Created);
        var admin = api.Client(R.Admin);
        await ApiAssert.Ok(await admin.PostAsync(new Uri($"/v1/apps/{app}/maps/1/publish", UriKind.Relative), null));
        Guid searchId;
        await using (var db = api.DbA())
        {
            searchId = (await db.Playbooks.SingleAsync(p => p.AppId == app && p.Key == "customers.search")).Id;
        }

        await ApiAssert.Ok(await admin.PostAsync(new Uri($"/v1/apps/{app}/playbooks/{searchId}/publish", UriKind.Relative), null));

        var playbooks = doc["playbooks"]!.AsArray();
        playbooks.Single(p => p!["key"]!.GetValue<string>() == "customers.search")!["intent"] = "Find any customer";
        playbooks.Remove(playbooks.Single(p => p!["key"]!.GetValue<string>() == "reports.by_rep"));
        var second = await ApiAssert.Ok(await PostRaw(api.Client(R.Editor), ImportUrl(app), doc.ToJsonString()), HttpStatusCode.Created);
        var report = second.GetProperty("report");
        Assert.Equal(1, report.GetProperty("playbooks_updated").GetInt32());
        Assert.Equal(3, report.GetProperty("playbooks_unchanged").GetInt32());
        Assert.Equal(0, report.GetProperty("playbooks_created").GetInt32());
        Assert.Equal(1, report.GetProperty("playbooks_unpublished").GetInt32());
        Assert.Equal(2, second.GetProperty("map").GetProperty("version").GetInt32());

        var list = await ApiAssert.Ok(await api.Client(R.Viewer).GetAsync(new Uri($"/v1/apps/{app}/playbooks", UriKind.Relative)));
        Assert.Equal(5, list.GetArrayLength());
        Assert.Contains(list.EnumerateArray(), p => p.GetProperty("intent").GetString() == "Find any customer"
            && p.GetProperty("key").GetString() == "customers.search" && p.GetProperty("status").GetString() == "draft"
            && p.GetProperty("version").GetInt32() == 2);

        // A draft created through PUT inherits the import-only fields of the latest version.
        var put = new { notes = "v3", pages = new[] { new { page_key = "dashboard", url_pattern = "/", title = "D", purpose = "p" } },
            features = Array.Empty<object>() };
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/v1/apps/{app}/maps/3")
        {
            Content = System.Net.Http.Json.JsonContent.Create(put, options: ApiAssert.Snake),
        };
        request.Headers.TryAddWithoutValidation("If-None-Match", "*");
        await ApiAssert.Ok(await api.Client(R.Editor).SendAsync(request), HttpStatusCode.Created);
        var v3 = await ExportAsync(app, 3);
        Assert.Equal("Dashboard", v3["home_marker"]!.GetValue<string>());
        Assert.Equal("Globex", v3["sample_data"]!["customer"]!.GetValue<string>());
    }

    [Fact]
    public async Task Only_admins_add_forbidden_rules_and_a_refused_import_writes_nothing()
    {
        var app = await NewAppAsync();
        var doc = Minimal();
        doc["forbidden_rules"] = new JsonArray(new JsonObject
        {
            ["kind"] = "url", ["pattern"] = new JsonObject { ["glob"] = "**/admin/**" }, ["reason"] = "Admin area.",
        });
        await ApiAssert.Forbidden(await PostRaw(api.Client(R.Editor), ImportUrl(app), doc.ToJsonString()));
        await using (var db = api.DbA())
        {
            Assert.False(await db.ProductMaps.AnyAsync(m => m.AppId == app));
        }

        await ApiAssert.Ok(await PostRaw(api.Client(R.Owner), ImportUrl(app), doc.ToJsonString()), HttpStatusCode.Created);
        // The same rule again is not a change, so an editor may import it.
        await ApiAssert.Ok(await PostRaw(api.Client(R.Editor), ImportUrl(app), doc.ToJsonString()), HttpStatusCode.Created);
        await ApiAssert.Forbidden(await PostRaw(api.Client(R.Viewer), ImportUrl(app), Minimal().ToJsonString()));
    }

    [Fact]
    public async Task Invalid_documents_get_a_validation_report()
    {
        var app = await NewAppAsync();
        var doc = Minimal("Bad Key");
        doc["features"] = new JsonArray(new JsonObject { ["name"] = "F", ["page_keys"] = new JsonArray("nowhere") });
        doc["unknown"] = 1;
        var body = await ApiAssert.Problem(await PostRaw(api.Client(R.Editor), ImportUrl(app), doc.ToJsonString()),
            HttpStatusCode.BadRequest, "validation_failed");
        var errors = body.GetProperty("errors");
        Assert.True(errors.TryGetProperty("pages[0].page_key", out _), errors.ToString());
        Assert.True(errors.TryGetProperty("unknown", out _), errors.ToString());

        var semantic = Minimal();
        semantic["features"] = new JsonArray(new JsonObject { ["name"] = "F", ["page_keys"] = new JsonArray("nowhere") });
        await ApiAssert.Invalid(await PostRaw(api.Client(R.Editor), ImportUrl(app), semantic.ToJsonString()), "features[0].page_keys");
        await ApiAssert.Invalid(await PostRaw(api.Client(R.Editor), ImportUrl(app), "{ not json"), "body");
        await ApiAssert.Invalid(await PostRaw(api.Client(R.Editor), ImportUrl(app), string.Empty), "body");
        await ApiAssert.NotFound(await api.Client(R.Viewer).GetAsync(Export(app, 9)));
    }

    [Fact]
    public async Task Other_tenants_maps_cannot_be_imported_or_exported()
    {
        await ApiAssert.NotFound(await PostRaw(api.Client(R.Owner), ImportUrl(api.AppB), Minimal().ToJsonString()));
        await ApiAssert.NotFound(await api.Client(R.Owner).GetAsync(Export(api.AppB, 1)));
        await ApiAssert.NotFound(await api.Client(R.Owner, api.TenantB).GetAsync(Export(DevSeeder.FixtureAppId, 1)));
        await ApiAssert.NotFound(await PostRaw(api.Client(R.Owner, api.TenantB), ImportUrl(DevSeeder.FixtureAppId),
            Minimal().ToJsonString()));
    }
}
