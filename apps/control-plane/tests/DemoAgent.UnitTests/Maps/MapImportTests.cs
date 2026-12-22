using System.Text.Json;
using System.Text.Json.Nodes;
using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Core.Api.Maps;
using DemoAgent.Core.Api.Seed;

namespace DemoAgent.UnitTests.Maps;

public sealed class MapImportTests
{
    private const string BaseUrl = "https://demo.acme.test";

    private static JsonObject Minimal() => new()
    {
        ["format_version"] = 1,
        ["pages"] = new JsonArray(
            new JsonObject { ["page_key"] = "home", ["url_pattern"] = "/", ["title"] = "Home" },
            new JsonObject { ["page_key"] = "reports.sales", ["url_pattern"] = "/reports", ["title"] = "Sales" }),
    };

    private static JsonObject Playbook(string key = "reports.show", string page = "reports.sales") => new()
    {
        ["key"] = key,
        ["intent"] = "Show sales",
        ["trigger_phrases"] = new JsonArray("sales", "revenue", "show sales"),
        ["steps"] = new JsonArray(new JsonObject
        {
            ["tool"] = "navigate", ["args"] = new JsonObject { ["page_key"] = page },
            ["narration"] = "Opening sales.", ["expect"] = new JsonObject { ["url_glob"] = "/reports" },
        }),
        ["success_check"] = new JsonObject { ["url_glob"] = "/reports" },
    };

    private static Dictionary<string, string[]> ErrorsOf(JsonNode doc)
    {
        var ex = Assert.Throws<ApiException>(() => MapImporter.Parse(doc.ToJsonString(), BaseUrl));
        Assert.Equal("validation_failed", ex.Code);
        Assert.Equal(400, ex.Status);
        return ex.Errors!.ToDictionary(e => e.Key, e => e.Value);
    }

    [Fact]
    public void Embedded_schema_is_the_contract_copy()
    {
        var source = Path.Combine(RepoRoot(), "packages", "contracts", "schemas", "api", "product_map_import.json");
        Assert.Equal(File.ReadAllText(source).ReplaceLineEndings(), MapImportSchema.LoadText().ReplaceLineEndings());
    }

    [Fact]
    public void Minimal_document_parses_with_defaults()
    {
        var doc = MapImporter.Parse(Minimal().ToJsonString(), BaseUrl);
        Assert.Equal(2, doc.Pages.Count);
        Assert.Empty(doc.Features);
        Assert.Empty(doc.Playbooks);
        Assert.Empty(doc.SampleData);
        Assert.Equal(string.Empty, doc.Pages[0].Purpose);
    }

    [Fact]
    public void Seed_file_is_a_valid_import_document_with_login_hints()
    {
        var seed = SeedFile.Load("http://fixture-app:4000/");
        Assert.Equal(["http://fixture-app:4000/login**"], seed.LoginUrlGlobs);
        Assert.Equal("Dashboard", seed.HomeMarker);
        Assert.Equal("Globex", seed.SampleData["customer"]);
        Assert.Equal(["customers.search", "invoice.create", "reports.by_rep", "dashboard.tour", "customers.activity"],
            seed.Playbooks.Select(p => p.Key));
        Assert.DoesNotContain(MapImporter.BaseUrlPlaceholder, JsonSerializer.Serialize(seed, MapImportDocument.Json),
            StringComparison.Ordinal);
    }

    [Fact]
    public void Base_url_placeholder_is_replaced_in_every_string()
    {
        var doc = Minimal();
        doc["login_url_globs"] = new JsonArray("{base_url}/login**");
        doc["sample_data"] = new JsonObject { ["site"] = "{base_url}/x" };
        var parsed = MapImporter.Parse(doc.ToJsonString(), BaseUrl + "/");
        Assert.Equal([BaseUrl + "/login**"], parsed.LoginUrlGlobs);
        Assert.Equal(BaseUrl + "/x", parsed.SampleData["site"]);
    }

    [Fact]
    public void Schema_errors_name_the_field()
    {
        var doc = Minimal();
        doc["pages"]![0]!["page_key"] = "Bad Key";
        doc["pages"]![1]!.AsObject().Remove("title");
        doc["surprise"] = true;
        doc["format_version"] = 2;
        var errors = ErrorsOf(doc);
        Assert.Contains("pages[0].page_key", errors.Keys);
        Assert.Equal(["This field is required."], errors["pages[1].title"]);
        Assert.Equal(["This field is not part of the import format."], errors["surprise"]);
        Assert.Contains("format_version", errors.Keys);
    }

    [Fact]
    public void Missing_pages_and_bad_playbook_shapes_are_rejected()
    {
        var empty = new JsonObject { ["format_version"] = 1, ["pages"] = new JsonArray() };
        Assert.Contains("pages", ErrorsOf(empty).Keys);

        var doc = Minimal();
        var playbook = Playbook();
        playbook["trigger_phrases"] = new JsonArray("only one");
        playbook["steps"]![0]!["tool"] = "run_javascript";
        playbook["steps"]![0]!["expect"] = new JsonObject { ["url_glob"] = "/a", ["element"] = new JsonObject { ["role"] = "tab", ["name"] = "x" } };
        doc["playbooks"] = new JsonArray(playbook);
        var errors = ErrorsOf(doc);
        Assert.Contains("playbooks[0].trigger_phrases", errors.Keys);
        Assert.Contains("playbooks[0].steps[0].tool", errors.Keys);
        Assert.Contains("playbooks[0].steps[0].expect", errors.Keys);
    }

    [Fact]
    public void Semantic_errors_are_reported_together()
    {
        var doc = Minimal();
        doc["pages"]!.AsArray().Add(new JsonObject { ["page_key"] = "home", ["url_pattern"] = "/again", ["title"] = "Again" });
        doc["features"] = new JsonArray(
            new JsonObject { ["name"] = "Sales", ["page_keys"] = new JsonArray("reports.sales") },
            new JsonObject { ["name"] = "Sales", ["page_keys"] = new JsonArray("nowhere") });
        var selector = Playbook("b");
        selector["steps"]![0]!["args"] = new JsonObject { ["selector"] = "#delete" };
        doc["playbooks"] = new JsonArray(Playbook("a", "missing.page"), Playbook("a"), selector);
        doc["login_url_globs"] = new JsonArray("/login**");
        doc["forbidden_rules"] = new JsonArray(
            new JsonObject { ["kind"] = "url", ["pattern"] = new JsonObject { ["method"] = "GET" }, ["reason"] = "r" },
            new JsonObject { ["kind"] = "element", ["pattern"] = new JsonObject { ["name_regex"] = "(unclosed" }, ["reason"] = "r" },
            new JsonObject { ["kind"] = "request", ["pattern"] = new JsonObject { ["method"] = "DELETE", ["url_glob"] = "**" }, ["reason"] = "ok" });
        var errors = ErrorsOf(doc);
        Assert.Contains("pages[2].page_key", errors.Keys);
        Assert.Contains("features[1].name", errors.Keys);
        Assert.Contains("features[1].page_keys", errors.Keys);
        Assert.Contains("playbooks[0].steps", errors.Keys);
        Assert.Contains("playbooks[1].key", errors.Keys);
        Assert.Contains("playbooks[2].steps", errors.Keys);
        Assert.Contains("login_url_globs[0]", errors.Keys);
        Assert.Contains("forbidden_rules[0].pattern", errors.Keys);
        Assert.Contains("forbidden_rules[1].pattern", errors.Keys);
        Assert.DoesNotContain("forbidden_rules[2].pattern", errors.Keys);
    }

    [Fact]
    public void Reach_steps_are_checked_like_playbook_steps()
    {
        var doc = Minimal();
        doc["pages"]![1]!["reach_steps"] = new JsonArray(
            new JsonObject { ["tool"] = "click", ["args"] = new JsonObject { ["xpath"] = "//a" } },
            new JsonObject { ["tool"] = "navigate", ["args"] = new JsonObject { ["page_key"] = "ghost" } });
        var errors = ErrorsOf(doc);
        Assert.Equal(2, errors["pages[1].reach_steps"].Length);
    }

    [Fact]
    public void Malformed_json_is_a_body_error()
    {
        var ex = Assert.Throws<ApiException>(() => MapImporter.Parse("{ not json", BaseUrl));
        Assert.Equal(["The document is not valid JSON."], ex.Errors!["body"]);
    }

    [Fact]
    public void Rule_keys_ignore_property_order()
    {
        using var a = JsonDocument.Parse("""{"role":"button","name_regex":"x"}""");
        using var b = JsonDocument.Parse("""{"name_regex":"x","role":"button"}""");
        Assert.Equal(MapImporter.RuleKey("element", a.RootElement), MapImporter.RuleKey("element", b.RootElement));
        Assert.NotEqual(MapImporter.RuleKey("url", a.RootElement), MapImporter.RuleKey("element", b.RootElement));
    }

    [Fact]
    public void Playbook_content_comparison_detects_changes()
    {
        var imported = MapImporter.Parse(With(Playbook()).ToJsonString(), BaseUrl).Playbooks[0];
        var stored = new Playbook
        {
            Id = Guid.CreateVersion7(), TenantId = Guid.CreateVersion7(), AppId = Guid.CreateVersion7(), Intent = imported.Intent,
            TriggerPhrases = [.. imported.TriggerPhrases], Steps = Json.Doc(imported.Steps), SuccessCheck = Json.Doc(imported.SuccessCheck),
        };
        Assert.True(MapImporter.SameContent(stored, imported));
        Assert.False(MapImporter.SameContent(stored, imported with { Intent = "Other" }));
        Assert.False(MapImporter.SameContent(stored, imported with { ParamsSchema = JsonDocument.Parse("{}").RootElement }));
        Assert.Equal("playbook_" + stored.Id.ToString("N"), MapExporter.ExportKeyOf(stored));
    }

    [Fact]
    public void Login_hints_come_from_the_app_then_the_map_field_by_field()
    {
        var app = new TargetApp
        {
            Id = Guid.CreateVersion7(), TenantId = Guid.CreateVersion7(), Name = "A", BaseUrl = BaseUrl, UrlAllowlist = [],
            LoginMethod = "password", CredentialRef = "x",
            LoginScript = JsonDocument.Parse("""{"login_url_globs":["https://a/login**", 3],"home_marker":"Home"}"""),
        };
        var legacy = new ProductMap { Id = Guid.CreateVersion7(), TenantId = app.TenantId, AppId = app.Id, Version = 1, Status = "draft", Source = "manual" };
        Assert.Equal(new LoginHints(["https://a/login**"], "Home").ToString(), LoginHints.Of(legacy, app).ToString());
        var current = new ProductMap
        {
            Id = legacy.Id, TenantId = app.TenantId, AppId = app.Id, Version = 2, Status = "draft", Source = "import",
            LoginUrlGlobs = ["https://b/sign-in"], HomeMarker = null,
        };
        var hints = LoginHints.Of(current, app); // ADR 0041: the app's own hints win
        Assert.Equal(["https://a/login**"], hints.LoginUrlGlobs);
        Assert.Equal("Home", hints.HomeMarker);
        var none = app.With(null);
        Assert.Empty(LoginHints.Of(legacy, none).LoginUrlGlobs);
        Assert.Equal(["https://b/sign-in"], LoginHints.Of(current, none).LoginUrlGlobs);
        Assert.Equal(string.Empty, LoginHints.Of(current, none).HomeMarker);
    }

    [Fact]
    public void Base_url_substitution_keeps_non_strings()
    {
        var node = JsonNode.Parse("""{"a":[1,true,null,"{base_url}/x"],"b":{"c":"y"}}""")!;
        Assert.Equal("""{"a":[1,true,null,"h/x"],"b":{"c":"y"}}""", MapImporter.Substitute(node, "h").ToJsonString());
    }

    private static JsonObject With(JsonObject playbook)
    {
        var doc = Minimal();
        doc["playbooks"] = new JsonArray(playbook);
        return doc;
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "packages", "contracts")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}

internal static class TargetAppTestExtensions
{
    public static TargetApp With(this TargetApp app, JsonDocument? loginScript) => new()
    {
        Id = app.Id, TenantId = app.TenantId, Name = app.Name, BaseUrl = app.BaseUrl, UrlAllowlist = app.UrlAllowlist,
        LoginMethod = app.LoginMethod, CredentialRef = app.CredentialRef, LoginScript = loginScript,
    };
}
