using System.Net;
using System.Text.Json;
using DemoAgent.Core.Api.Seed;
using R = DemoAgent.Core.Api.Auth.Roles;

namespace DemoAgent.IntegrationTests.Api;

[Collection(ApiTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class AppApiTests(ApiFixture api)
{
    internal static object NewApp(string name = "CRM") => new
    {
        name,
        base_url = "https://crm.example.test",
        url_allowlist = new[] { "https://crm.example.test/**" },
        login_method = "password",
        zoom_percent = 110,
    };

    [Fact]
    public async Task Admin_creates_and_updates_an_app_and_viewer_reads_it()
    {
        var admin = api.Client(R.Admin);
        var created = await ApiAssert.Ok(await admin.PostJson("/v1/apps", NewApp()), HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        Assert.Equal("draft", created.GetProperty("status").GetString());
        Assert.False(created.GetProperty("has_credentials").GetBoolean());
        Assert.False(created.TryGetProperty("credential_ref", out _));

        var updated = await ApiAssert.Ok(await admin.PutJson($"/v1/apps/{id}", NewApp("CRM 2")));
        Assert.Equal("CRM 2", updated.GetProperty("name").GetString());
        var list = await ApiAssert.Ok(await api.Client(R.Viewer).GetAsync(new Uri("/v1/apps", UriKind.Relative)));
        Assert.Contains(list.EnumerateArray(), a => a.GetProperty("id").GetGuid() == id);
        Assert.DoesNotContain(list.EnumerateArray(), a => a.GetProperty("id").GetGuid() == api.AppB);
    }

    [Fact]
    public async Task Invalid_app_is_rejected()
    {
        var admin = api.Client(R.Admin);
        await ApiAssert.Invalid(await admin.PostJson("/v1/apps", new
        {
            name = "X", base_url = "ftp://x", url_allowlist = new[] { "https://x/**" }, login_method = "password",
        }), "base_url");
        await ApiAssert.Invalid(await admin.PostJson("/v1/apps", new
        {
            name = "X", base_url = "https://x.test", url_allowlist = Array.Empty<string>(), login_method = "password",
        }), "url_allowlist");
        await ApiAssert.Invalid(await admin.PostJson("/v1/apps", new
        {
            name = "X", base_url = "https://x.test", url_allowlist = new[] { "*.x.test" }, login_method = "magic",
        }), "login_method");
    }

    [Fact]
    public async Task Editor_cannot_create_apps_or_set_credentials()
    {
        var editor = api.Client(R.Editor);
        await ApiAssert.Forbidden(await editor.PostJson("/v1/apps", NewApp()));
        await ApiAssert.Forbidden(await editor.PutJson($"/v1/apps/{DevSeeder.FixtureAppId}/credentials",
            new { username = "u", password = "p" }));
    }

    [Fact]
    public async Task Credentials_go_to_the_secret_store_and_are_never_echoed()
    {
        var admin = api.Client(R.Admin);
        var created = await ApiAssert.Ok(await admin.PostJson("/v1/apps", NewApp("Secret app")), HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        var response = await admin.PutJson($"/v1/apps/{id}/credentials", new { username = "demo@x.test", password = "s3cret-pass" });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsStringAsync());

        var vault = JsonDocument.Parse(await File.ReadAllTextAsync(api.SecretPath)).RootElement;
        var secret = vault.GetProperty($"tenant/{api.TenantA}/app/{id}/login");
        Assert.Equal("s3cret-pass", secret.GetProperty("password").GetString());

        var read = await admin.GetAsync(new Uri($"/v1/apps/{id}", UriKind.Relative));
        var text = await read.Content.ReadAsStringAsync();
        Assert.DoesNotContain("s3cret-pass", text, StringComparison.Ordinal);
        Assert.True(JsonDocument.Parse(text).RootElement.GetProperty("has_credentials").GetBoolean());

        await using var db = api.DbA();
        Assert.Contains(db.AuditLog, a => a.Action == "app.credentials.set" && a.EntityId == id && a.After == null);
        await ApiAssert.Invalid(await admin.PutJson($"/v1/apps/{id}/credentials", new { username = "", password = "x" }), "username");
    }

    [Fact]
    public async Task Another_tenants_app_is_not_found()
    {
        var admin = api.Client(R.Admin);
        await ApiAssert.NotFound(await admin.GetAsync(new Uri($"/v1/apps/{api.AppB}", UriKind.Relative)));
        await ApiAssert.NotFound(await admin.PutJson($"/v1/apps/{api.AppB}", NewApp()));
        await ApiAssert.NotFound(await admin.PutJson($"/v1/apps/{api.AppB}/credentials", new { username = "u", password = "p" }));
        await ApiAssert.NotFound(await admin.PostAsync(new Uri($"/v1/apps/{api.AppB}/test-login", UriKind.Relative), null));
        Assert.False(File.Exists(api.SecretPath) && (await File.ReadAllTextAsync(api.SecretPath)).Contains(api.AppB.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task Test_login_is_queued_as_a_job_and_viewers_are_refused()
    {
        var created = await ApiAssert.Ok(await api.Client(R.Admin).PostJson("/v1/apps", NewApp("Login check")), HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        var response = await api.Client(R.Admin).PostAsync(new Uri($"/v1/apps/{id}/test-login", UriKind.Relative), null);
        var body = await ApiAssert.Ok(response, HttpStatusCode.Accepted);
        Assert.Equal("test_login", body.GetProperty("kind").GetString());
        Assert.Equal($"/v1/jobs/{body.GetProperty("job_id").GetGuid()}", response.Headers.Location?.ToString());
        await ApiAssert.Forbidden(await api.Client(R.Viewer).PostAsync(new Uri($"/v1/apps/{id}/test-login", UriKind.Relative), null));
    }
}
