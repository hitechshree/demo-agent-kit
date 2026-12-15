using DemoAgent.Shared.Http;
using System.Text.Json;
using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Auth;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Core.Api.Endpoints;
using DemoAgent.Core.Api.Services;
using DemoAgent.Shared.Secrets;
using DemoAgent.Shared.Storage;

namespace DemoAgent.UnitTests.Api;

public sealed class CoreApiHelperTests
{
    [Theory]
    [InlineData("a,b,c\n1,2,3\n", 2, 3)]
    [InlineData("name,company\r\n\"Doe, Jane\",\"Acme \"\"Big\"\" Co\"\r\n", 2, 2)]
    [InlineData("x\n\n\ny\n", 2, 1)]
    [InlineData("", 0, 0)]
    public void Csv_parses_quotes_commas_and_blank_lines(string text, int rows, int columns)
    {
        var parsed = Csv.Parse(text);
        Assert.Equal(rows, parsed.Count);
        Assert.All(parsed, r => Assert.Equal(columns, r.Length));
    }

    [Fact]
    public void Csv_keeps_quoted_values_intact()
    {
        var parsed = Csv.Parse("\"Doe, Jane\",\"Acme \"\"Big\"\" Co\",\"two\nlines\"\n");
        Assert.Equal(["Doe, Jane", "Acme \"Big\" Co", "two\nlines"], parsed[0]);
    }

    [Theory]
    [InlineData("=SUM(A1)", "'=SUM(A1)")]
    [InlineData("+1", "'+1")]
    [InlineData("-1", "'-1")]
    [InlineData("@cmd", "'@cmd")]
    [InlineData("a,b", "\"a,b\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [InlineData(null, "")]
    [InlineData("plain", "plain")]
    public void Csv_escapes_and_guards_formulas(string? value, string expected) => Assert.Equal(expected, Csv.Escape(value));

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("a/../../outside.txt")]
    [InlineData("/etc/passwd")]
    [InlineData("C:\\Windows\\win.ini")]
    [InlineData(" ")]
    public void File_object_store_rejects_keys_outside_its_root(string key)
    {
        var store = new FileObjectStore(Path.Combine(Path.GetTempPath(), "da-os-" + Guid.NewGuid().ToString("N")));
        Assert.ThrowsAny<ArgumentException>(() => store.Resolve(key));
    }

    [Fact]
    public async Task File_object_store_round_trips_and_deletes()
    {
        var root = Path.Combine(Path.GetTempPath(), "da-os-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new FileObjectStore(root);
            await store.PutAsync("tenant/t1/k.txt", new MemoryStream("hello"u8.ToArray()), "text/plain", default);
            await using (var read = await store.GetAsync("tenant/t1/k.txt", default))
            {
                Assert.NotNull(read);
                Assert.Equal("hello", await new StreamReader(read).ReadToEndAsync());
            }

            await store.DeleteAsync("tenant/t1/k.txt", default);
            Assert.Null(await store.GetAsync("tenant/t1/k.txt", default));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task File_secret_store_keeps_other_entries_when_setting_one()
    {
        var path = Path.Combine(Path.GetTempPath(), "da-vault-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            await File.WriteAllTextAsync(path, """{ "existing": { "k": "v" } }""");
            using var store = new FileSecretStore(path);
            await store.SetAsync("tenant/a/app/b/login", new Dictionary<string, string> { ["username"] = "u", ["password"] = "p" }, default);
            Assert.Equal("v", (await store.GetAsync("existing", default))!["k"]);
            Assert.Equal("p", (await store.GetAsync("tenant/a/app/b/login", default))!["password"]);
            Assert.Null(await store.GetAsync("missing", default));
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task File_secret_store_reads_missing_file_as_empty_and_rejects_non_objects()
    {
        var path = Path.Combine(Path.GetTempPath(), "da-vault-" + Guid.NewGuid().ToString("N") + ".json");
        using var store = new FileSecretStore(path);
        Assert.Null(await store.GetAsync("x", default));
        await File.WriteAllTextAsync(path, "[]");
        try
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => store.GetAsync("x", default));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("""[{"tool":"navigate","args":{"page_key":"home"}}]""", null)]
    [InlineData("""[]""", "steps must be an array")]
    [InlineData("""{"tool":"navigate"}""", "steps must be an array")]
    [InlineData("""[{"tool":"eval","args":{}}]""", "steps[0].tool")]
    [InlineData("""[{"tool":"click"}]""", "steps[0].args")]
    [InlineData("""[{"tool":"click","args":{"target":{"Selector":"#x"}}}]""", "steps[0] must target")]
    [InlineData("""[{"tool":"click","args":{"target":[{"xpath":"//a"}]}}]""", "steps[0] must target")]
    public void Playbook_steps_allow_only_typed_tools(string steps, string? problem)
    {
        var result = PlaybookSteps.Problem(JsonDocument.Parse(steps).RootElement);
        if (problem is null)
        {
            Assert.Null(result);
        }
        else
        {
            Assert.StartsWith(problem, result, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Map_publish_rules_report_every_problem()
    {
        var map = new MapResponse(Guid.NewGuid(), Guid.NewGuid(), 1, "draft", "manual", null, DateTimeOffset.UtcNow, null,
            [new MapPageDto("home", "/", "Home", "Start", null, null, null)],
            [new FeatureDto("F", "d", null, ["home", "gone"], null, 1)], []);
        var playbook = new Playbook
        {
            Id = Guid.NewGuid(), TenantId = Guid.NewGuid(), AppId = Guid.NewGuid(), Intent = "Show", TriggerPhrases = ["x"],
            Steps = JsonDocument.Parse("""[{"tool":"navigate","args":{"page_key":"missing"}},{"tool":"click","args":{}}]"""),
            SuccessCheck = JsonDocument.Parse("{}"),
        };
        var problems = MapPublishRules.Check(map, [playbook]);
        Assert.Contains("features[0].page_keys", problems.Keys);
        Assert.Contains($"playbooks.{playbook.Id}", problems.Keys);
        Assert.DoesNotContain("pages", problems.Keys);

        var empty = map with { Pages = [], Features = [] };
        Assert.Contains("pages", MapPublishRules.Check(empty, []).Keys);
    }

    [Theory]
    [InlineData(Roles.Viewer, new[] { "viewer", "editor", "admin", "owner" })]
    [InlineData(Roles.Admin, new[] { "admin", "owner" })]
    [InlineData(Roles.Owner, new[] { "owner" })]
    public void Role_policies_admit_the_role_and_every_higher_one(string minimum, string[] expected) =>
        Assert.Equal(expected, Roles.AtLeast(minimum));

    [Fact]
    public void Unknown_role_has_no_policy() => Assert.Throws<ArgumentOutOfRangeException>(() => Roles.AtLeast("guest"));

    [Theory]
    [InlineData(400, "validation_failed")]
    [InlineData(401, "unauthorized")]
    [InlineData(402, "quota_exceeded")]
    [InlineData(403, "forbidden")]
    [InlineData(404, "not_found")]
    [InlineData(409, "conflict")]
    [InlineData(429, "rate_limited")]
    [InlineData(503, "no_capacity")]
    [InlineData(500, "internal")]
    [InlineData(418, "internal")]
    public void Status_codes_map_to_spec_error_codes(int status, string code) => Assert.Equal(code, ErrorCodes.ForStatus(status));

    [Theory]
    [InlineData("Visitor.Email", "visitor.email")]
    [InlineData("Pages[0].PageKey", "pages[0].page_key")]
    [InlineData("MaxUses", "max_uses")]
    public void Validation_errors_use_snake_case_paths(string property, string expected) =>
        Assert.Equal(expected, ValidationFilter<object>.SnakeCasePath(property));

    [Fact]
    public async Task Unavailable_services_name_the_task_that_provides_them()
    {
        var services = new UnavailableServices();
        Assert.Null(await services.AssignAsync(new WorkerRequest(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "en", "widget"), default));
        var ex = await Assert.ThrowsAsync<ApiException>(() => services.EnqueueAsync(Guid.NewGuid(), Guid.NewGuid(), default));
        Assert.Equal(ErrorCodes.NoCapacity, ex.Code);
        Assert.Contains("1.8", ex.Detail, StringComparison.Ordinal);
        await Assert.ThrowsAsync<ApiException>(() => services.EndAsync(Guid.NewGuid(), Guid.NewGuid(), "x", default));
        await Assert.ThrowsAsync<ApiException>(() => services.TestLoginAsync(null!, default));
        await Assert.ThrowsAsync<ApiException>(() => services.TestPlaybookAsync(null!, default));
        await Assert.ThrowsAsync<ApiException>(() => services.PreviewVoiceAsync(null!, "t", "en", default));
    }
}
