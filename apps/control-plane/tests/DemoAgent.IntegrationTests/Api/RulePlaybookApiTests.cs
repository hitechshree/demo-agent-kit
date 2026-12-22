using System.Net;
using DemoAgent.Core.Api.Seed;
using Microsoft.EntityFrameworkCore;
using R = DemoAgent.Core.Api.Auth.Roles;

namespace DemoAgent.IntegrationTests.Api;

[Collection(ApiTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class RulePlaybookApiTests(ApiFixture api)
{
    private static readonly Guid App = DevSeeder.FixtureAppId;

    private static object Rule(string reason = "Never delete data") =>
        new { kind = "element", pattern = new { role = "button", name_regex = "(?i)^delete$" }, reason };

    private static object Playbook(string pageKey = "customers.list", object? extraArgs = null) => new
    {
        intent = "Show customers",
        trigger_phrases = new[] { "show customers" },
        steps = new object[]
        {
            new { tool = "navigate", args = extraArgs ?? new { page_key = pageKey }, narration = "Opening customers." },
        },
        success_check = new { url_glob = "/customers" },
    };

    [Fact]
    public async Task Admin_manages_forbidden_rules_and_every_change_is_audited()
    {
        var admin = api.Client(R.Admin);
        var created = await ApiAssert.Ok(await admin.PostJson($"/v1/apps/{App}/forbidden-rules", Rule()), HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        await ApiAssert.Ok(await admin.PutJson($"/v1/apps/{App}/forbidden-rules/{id}", Rule("Updated")));
        var read = await ApiAssert.Ok(await admin.GetAsync(new Uri($"/v1/apps/{App}/forbidden-rules/{id}", UriKind.Relative)));
        Assert.Equal("Updated", read.GetProperty("reason").GetString());
        await ApiAssert.Ok(await admin.DeleteAsync(new Uri($"/v1/apps/{App}/forbidden-rules/{id}", UriKind.Relative)), HttpStatusCode.NoContent);

        await using var db = api.DbA();
        var actions = await db.AuditLog.Where(a => a.EntityId == id).OrderBy(a => a.At).Select(a => a.Action).ToListAsync();
        Assert.Equal(["forbidden_rule.create", "forbidden_rule.update", "forbidden_rule.delete"], actions);
        Assert.All(await db.AuditLog.Where(a => a.EntityId == id).ToListAsync(), a => Assert.Equal(DevSeeder.OwnerUserId, a.ActorUserId));
    }

    [Fact]
    public async Task Forbidden_rules_are_admin_only_validated_and_tenant_scoped()
    {
        await ApiAssert.Forbidden(await api.Client(R.Editor).PostJson($"/v1/apps/{App}/forbidden-rules", Rule()));
        await ApiAssert.Forbidden(await api.Client(R.Viewer).GetAsync(new Uri($"/v1/apps/{App}/forbidden-rules", UriKind.Relative)));
        await ApiAssert.Invalid(await api.Client(R.Admin).PostJson($"/v1/apps/{App}/forbidden-rules",
            new { kind = "vibe", pattern = new { }, reason = "" }), "kind");
        await ApiAssert.NotFound(await api.Client(R.Admin).PostJson($"/v1/apps/{api.AppB}/forbidden-rules", Rule()));
        await ApiAssert.NotFound(await api.Client(R.Admin).GetAsync(new Uri($"/v1/apps/{api.AppB}/forbidden-rules", UriKind.Relative)));
    }

    [Fact]
    public async Task Forbidden_rule_patterns_are_checked_per_kind_and_regexes_for_redos()
    {
        var admin = api.Client(R.Admin);
        var path = $"/v1/apps/{App}/forbidden-rules";
        await ApiAssert.Invalid(await admin.PostJson(path,
            new { kind = "element", pattern = new { role = "button", name = "Delete" }, reason = "r" }), "pattern");
        await ApiAssert.Invalid(await admin.PostJson(path, new { kind = "url", pattern = new { url_glob = "/x" }, reason = "r" }), "pattern");
        await ApiAssert.Invalid(await admin.PostJson(path,
            new { kind = "request", pattern = new { method = "BREW", url_glob = "**" }, reason = "r" }), "pattern");
        await ApiAssert.Invalid(await admin.PostJson(path,
            new { kind = "element", pattern = new { name_regex = "^(a|aa)+$" }, reason = "r" }), "pattern");
        await ApiAssert.Invalid(await admin.PostJson(path,
            new { kind = "element", pattern = new { name_regex = "(unclosed" }, reason = "r" }), "pattern");
    }

    [Fact]
    public async Task Playbook_lifecycle_edit_publish_and_test()
    {
        var editor = api.Client(R.Editor);
        var created = await ApiAssert.Ok(await editor.PostJson($"/v1/apps/{App}/playbooks", Playbook()), HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        Assert.Equal("draft", created.GetProperty("status").GetString());

        await ApiAssert.Forbidden(await editor.PostAsync(new Uri($"/v1/apps/{App}/playbooks/{id}/publish", UriKind.Relative), null));
        var published = await ApiAssert.Ok(await api.Client(R.Admin).PostAsync(new Uri($"/v1/apps/{App}/playbooks/{id}/publish", UriKind.Relative), null));
        Assert.Equal("published", published.GetProperty("status").GetString());

        var edited = await ApiAssert.Ok(await editor.PutJson($"/v1/apps/{App}/playbooks/{id}", Playbook()));
        Assert.Equal("draft", edited.GetProperty("status").GetString());
        Assert.Equal(2, edited.GetProperty("version").GetInt32());

        var test = await ApiAssert.Ok(await editor.PostAsync(new Uri($"/v1/apps/{App}/playbooks/{id}/test", UriKind.Relative), null),
            HttpStatusCode.Accepted);
        Assert.Equal("running", test.GetProperty("status").GetString());
        Assert.Equal("test_playbook", test.GetProperty("kind").GetString());
        var list = await ApiAssert.Ok(await api.Client(R.Viewer).GetAsync(new Uri($"/v1/apps/{App}/playbooks", UriKind.Relative)));
        Assert.Contains(list.EnumerateArray(), p => p.GetProperty("id").GetGuid() == id);
        await ApiAssert.Ok(await editor.DeleteAsync(new Uri($"/v1/apps/{App}/playbooks/{id}", UriKind.Relative)), HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Publishing_a_playbook_on_an_unknown_page_is_rejected()
    {
        var created = await ApiAssert.Ok(await api.Client(R.Editor).PostJson($"/v1/apps/{App}/playbooks", Playbook("nowhere.page")),
            HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        await ApiAssert.Invalid(await api.Client(R.Admin).PostAsync(new Uri($"/v1/apps/{App}/playbooks/{id}/publish", UriKind.Relative), null),
            "steps");
    }

    [Theory]
    [InlineData("selector")]
    [InlineData("xpath")]
    [InlineData("script")]
    public async Task Playbook_steps_with_selectors_or_scripts_are_rejected(string key)
    {
        var args = new Dictionary<string, object> { ["page_key"] = "customers.list", [key] = "#x" };
        await ApiAssert.Invalid(await api.Client(R.Editor).PostJson($"/v1/apps/{App}/playbooks", Playbook(extraArgs: args)), "steps");
    }

    [Fact]
    public async Task Playbooks_check_roles_and_tenant()
    {
        await ApiAssert.Forbidden(await api.Client(R.Viewer).PostJson($"/v1/apps/{App}/playbooks", Playbook()));
        await ApiAssert.Invalid(await api.Client(R.Editor).PostJson($"/v1/apps/{App}/playbooks",
            new { intent = "x", trigger_phrases = new[] { "x" }, steps = new[] { new { tool = "run_js", args = new { } } }, success_check = new { } }),
            "steps");
        await ApiAssert.NotFound(await api.Client(R.Editor).PostJson($"/v1/apps/{api.AppB}/playbooks", Playbook()));
        await ApiAssert.NotFound(await api.Client(R.Viewer).GetAsync(new Uri($"/v1/apps/{api.AppB}/playbooks", UriKind.Relative)));
    }
}
