using System.Net;
using System.Net.Http.Headers;
using DemoAgent.Core.Api.Seed;
using Microsoft.EntityFrameworkCore;
using R = DemoAgent.Core.Api.Auth.Roles;

namespace DemoAgent.IntegrationTests.Api;

[Collection(ApiTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class KnowledgeLinkApiTests(ApiFixture api)
{
    private static object Source(string uri = "https://docs.example.test/pricing") =>
        new { type = "url", uri, title = "Pricing", max_pages = 10 };

    private static MultipartFormDataContent Upload(string fileName, byte[] bytes, Guid? appId = null)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "file", fileName);
        if (appId is { } id)
        {
            form.Add(new StringContent(id.ToString()), "app_id");
        }

        return form;
    }

    [Fact]
    public async Task Editor_manages_sources_and_queues_ingestion()
    {
        var editor = api.Client(R.Editor);
        var created = await ApiAssert.Ok(await editor.PostJson("/v1/knowledge-sources", Source()), HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        Assert.Equal("pending", created.GetProperty("status").GetString());
        await ApiAssert.Ok(await editor.PutJson($"/v1/knowledge-sources/{id}", Source("https://docs.example.test/v2")));
        await ApiAssert.Ok(await editor.PostAsync(new Uri($"/v1/knowledge-sources/{id}/ingest", UriKind.Relative), null), HttpStatusCode.Accepted);
        Assert.Contains(id, api.Fakes.Enqueued);
        var list = await ApiAssert.Ok(await api.Client(R.Viewer).GetAsync(new Uri("/v1/knowledge-sources", UriKind.Relative)));
        Assert.Contains(list.EnumerateArray(), s => s.GetProperty("id").GetGuid() == id);
        await ApiAssert.Ok(await editor.DeleteAsync(new Uri($"/v1/knowledge-sources/{id}", UriKind.Relative)), HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Sources_are_validated_role_checked_and_tenant_scoped()
    {
        var editor = api.Client(R.Editor);
        await ApiAssert.Invalid(await editor.PostJson("/v1/knowledge-sources", new { type = "url", uri = "file:///etc/passwd" }), "uri");
        await ApiAssert.Invalid(await editor.PostJson("/v1/knowledge-sources", new { type = "file", uri = "https://x.test" }), "type");
        await ApiAssert.Invalid(await editor.PostJson("/v1/knowledge-sources", new { type = "url", uri = "https://x.test", app_id = api.AppB }), "app_id");
        await ApiAssert.Forbidden(await api.Client(R.Viewer).PostJson("/v1/knowledge-sources", Source()));

        var other = await ApiAssert.Ok(await api.Client(R.Editor, api.TenantB).PostJson("/v1/knowledge-sources", Source()), HttpStatusCode.Created);
        var otherId = other.GetProperty("id").GetGuid();
        await ApiAssert.NotFound(await editor.GetAsync(new Uri($"/v1/knowledge-sources/{otherId}", UriKind.Relative)));
        await ApiAssert.NotFound(await editor.PostAsync(new Uri($"/v1/knowledge-sources/{otherId}/ingest", UriKind.Relative), null));
        await ApiAssert.NotFound(await editor.DeleteAsync(new Uri($"/v1/knowledge-sources/{otherId}", UriKind.Relative)));
    }

    [Fact]
    public async Task Upload_stores_the_file_and_creates_a_file_source()
    {
        using var form = Upload("Security Overview.md", "# Security\nSOC 2 Type II."u8.ToArray(), DevSeeder.FixtureAppId);
        var created = await ApiAssert.Ok(await api.Client(R.Editor).PostAsync(new Uri("/v1/knowledge/upload", UriKind.Relative), form),
            HttpStatusCode.Created);
        Assert.Equal("file", created.GetProperty("type").GetString());
        var key = created.GetProperty("uri").GetString()!;
        Assert.StartsWith($"tenant/{api.TenantA}/knowledge/", key, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(api.ObjectRoot, key)));
        Assert.Contains(created.GetProperty("id").GetGuid(), api.Fakes.Enqueued);
    }

    [Fact]
    public async Task Upload_rejects_unknown_types_and_empty_files()
    {
        using var exe = Upload("tool.exe", [1, 2, 3]);
        await ApiAssert.Invalid(await api.Client(R.Editor).PostAsync(new Uri("/v1/knowledge/upload", UriKind.Relative), exe), "file");
        using var empty = Upload("empty.txt", []);
        await ApiAssert.Invalid(await api.Client(R.Editor).PostAsync(new Uri("/v1/knowledge/upload", UriKind.Relative), empty), "file");
        using var forbidden = Upload("a.txt", [65]);
        await ApiAssert.Forbidden(await api.Client(R.Viewer).PostAsync(new Uri("/v1/knowledge/upload", UriKind.Relative), forbidden));
    }

    [Fact]
    public async Task Link_token_is_shown_once_and_stored_hashed()
    {
        var created = await ApiAssert.Ok(await api.Client(R.Editor).PostJson("/v1/links", new
        {
            app_id = DevSeeder.FixtureAppId, prefill = new { name = "Priya", email = "priya@acme.test" }, expires_in_days = 7, max_uses = 2,
        }), HttpStatusCode.Created);
        var url = created.GetProperty("url").GetString()!;
        Assert.StartsWith("https://demo.test/d/", url, StringComparison.Ordinal);
        Assert.True(created.GetProperty("token_shown_once").GetBoolean());
        var token = url[(url.LastIndexOf('/') + 1)..];
        Assert.True(token.Length >= 40);

        await using var db = api.DbA();
        var stored = await db.LinkTokens.SingleAsync(l => l.Id == created.GetProperty("id").GetGuid());
        Assert.NotEqual(token, stored.TokenHash);
        Assert.Equal(64, stored.TokenHash.Length);
        Assert.Equal(2, stored.MaxUses);
        Assert.Equal(DevSeeder.OwnerUserId, stored.CreatedBy);
    }

    [Fact]
    public async Task Links_are_validated_role_checked_and_tenant_scoped()
    {
        await ApiAssert.Invalid(await api.Client(R.Editor).PostJson("/v1/links",
            new { app_id = DevSeeder.FixtureAppId, max_uses = 0 }), "max_uses");
        await ApiAssert.Invalid(await api.Client(R.Editor).PostJson("/v1/links",
            new { app_id = DevSeeder.FixtureAppId, prefill = new { email = "nope" } }), "prefill.email");
        await ApiAssert.Forbidden(await api.Client(R.Viewer).PostJson("/v1/links", new { app_id = DevSeeder.FixtureAppId }));
        await ApiAssert.NotFound(await api.Client(R.Editor).PostJson("/v1/links", new { app_id = api.AppB }));
    }

    [Fact]
    public async Task Bulk_links_turn_a_csv_into_urls_and_guard_formulas()
    {
        var csv = "name,email,company\r\nPriya,priya@acme.test,\"Acme, Inc\"\r\n=cmd,raj@beta.test,Beta\r\n";
        using var form = Upload("leads.csv", System.Text.Encoding.UTF8.GetBytes(csv));
        form.Add(new StringContent(DevSeeder.FixtureAppId.ToString()), "app_id");
        var response = await api.Client(R.Editor).PostAsync(new Uri("/v1/links/bulk", UriKind.Relative), form);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/csv", response.Content.Headers.ContentType?.MediaType);
        var lines = (await response.Content.ReadAsStringAsync()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.Contains("\"Acme, Inc\"", lines[1], StringComparison.Ordinal);
        Assert.Contains("https://demo.test/d/", lines[1], StringComparison.Ordinal);
        Assert.StartsWith("'=cmd", lines[2], StringComparison.Ordinal);

        using var bad = Upload("leads.csv", "email\r\nnot-an-email\r\n"u8.ToArray());
        bad.Add(new StringContent(DevSeeder.FixtureAppId.ToString()), "app_id");
        await ApiAssert.Invalid(await api.Client(R.Editor).PostAsync(new Uri("/v1/links/bulk", UriKind.Relative), bad), "file.row[1]");
    }
}
