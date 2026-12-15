using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DemoAgent.Core.Api.Seed;
using R = DemoAgent.Core.Api.Auth.Roles;

namespace DemoAgent.IntegrationTests.Api;

[Collection(ApiTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class MapApiTests(ApiFixture api)
{
    private static object MapBody(string notes = "v", string[]? featurePages = null) => new
    {
        notes,
        pages = new[]
        {
            new { page_key = "home", url_pattern = "/", title = "Home", purpose = "Start", reach_steps = Array.Empty<object>(), key_elements = Array.Empty<object>() },
            new { page_key = "reports.sales", url_pattern = "/reports/sales", title = "Sales", purpose = "Revenue", reach_steps = Array.Empty<object>(), key_elements = Array.Empty<object>() },
        },
        features = new[] { new { name = "Sales report", description = "Revenue by month", page_keys = featurePages ?? ["reports.sales"], priority = 2 } },
    };

    private async Task<Guid> NewAppAsync()
    {
        var created = await ApiAssert.Ok(await api.Client(R.Admin).PostJson("/v1/apps", AppApiTests.NewApp("Map app")), HttpStatusCode.Created);
        return created.GetProperty("id").GetGuid();
    }

    private static async Task<HttpResponseMessage> PutMap(HttpClient client, string url, object body, string? ifMatch, bool create = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, url) { Content = JsonContent.Create(body, options: ApiAssert.Snake) };
        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        if (create)
        {
            request.Headers.TryAddWithoutValidation("If-None-Match", "*");
        }

        return await client.SendAsync(request);
    }

    [Fact]
    public async Task Draft_map_lifecycle_create_edit_with_etag_publish()
    {
        var app = await NewAppAsync();
        var editor = api.Client(R.Editor);
        var created = await PutMap(editor, $"/v1/apps/{app}/maps/1", MapBody("first"), null, create: true);
        var body = await ApiAssert.Ok(created, HttpStatusCode.Created);
        var etag = created.Headers.ETag!.Tag;
        Assert.Equal(2, body.GetProperty("pages").GetArrayLength());

        var stale = await PutMap(editor, $"/v1/apps/{app}/maps/1", MapBody("second"), "\"stale\"");
        await ApiAssert.Problem(stale, HttpStatusCode.Conflict, "conflict");
        await ApiAssert.Invalid(await PutMap(editor, $"/v1/apps/{app}/maps/1", MapBody("second"), null), "If-Match");

        var edited = await PutMap(editor, $"/v1/apps/{app}/maps/1", MapBody("second"), etag);
        var editedBody = await ApiAssert.Ok(edited);
        Assert.Equal("second", editedBody.GetProperty("notes").GetString());
        Assert.NotEqual(etag, edited.Headers.ETag!.Tag);

        var get = await editor.GetAsync(new Uri($"/v1/apps/{app}/maps/1", UriKind.Relative));
        Assert.Equal(edited.Headers.ETag!.Tag, get.Headers.ETag!.Tag);

        await ApiAssert.Forbidden(await editor.PostAsync(new Uri($"/v1/apps/{app}/maps/1/publish", UriKind.Relative), null));
        var published = await ApiAssert.Ok(await api.Client(R.Admin).PostAsync(new Uri($"/v1/apps/{app}/maps/1/publish", UriKind.Relative), null));
        Assert.Equal("published", published.GetProperty("status").GetString());
        var appBody = await ApiAssert.Ok(await editor.GetAsync(new Uri($"/v1/apps/{app}", UriKind.Relative)));
        Assert.Equal("ready", appBody.GetProperty("status").GetString());

        await ApiAssert.Problem(await PutMap(editor, $"/v1/apps/{app}/maps/1", MapBody(), edited.Headers.ETag!.Tag),
            HttpStatusCode.Conflict, "conflict");

        var v2 = await PutMap(editor, $"/v1/apps/{app}/maps/2", MapBody("v2"), null, create: true);
        await ApiAssert.Ok(v2, HttpStatusCode.Created);
        await ApiAssert.Ok(await api.Client(R.Admin).PostAsync(new Uri($"/v1/apps/{app}/maps/2/publish", UriKind.Relative), null));
        var versions = await ApiAssert.Ok(await api.Client(R.Viewer).GetAsync(new Uri($"/v1/apps/{app}/maps", UriKind.Relative)));
        Assert.Equal(["published", "archived"], versions.EnumerateArray().Select(v => v.GetProperty("status").GetString()!).ToArray());
    }

    [Fact]
    public async Task Creating_a_version_out_of_sequence_conflicts()
    {
        var app = await NewAppAsync();
        await ApiAssert.Problem(await PutMap(api.Client(R.Editor), $"/v1/apps/{app}/maps/3", MapBody(), null, create: true),
            HttpStatusCode.Conflict, "conflict");
        await ApiAssert.NotFound(await PutMap(api.Client(R.Editor), $"/v1/apps/{app}/maps/1", MapBody(), "\"x\""));
    }

    [Fact]
    public async Task Publish_rejects_features_on_unknown_pages()
    {
        var app = await NewAppAsync();
        await ApiAssert.Ok(await PutMap(api.Client(R.Editor), $"/v1/apps/{app}/maps/1", MapBody(featurePages: ["nowhere"]), null, create: true),
            HttpStatusCode.Created);
        await ApiAssert.Invalid(await api.Client(R.Admin).PostAsync(new Uri($"/v1/apps/{app}/maps/1/publish", UriKind.Relative), null),
            "features[0].page_keys");
    }

    [Fact]
    public async Task Invalid_map_bodies_are_rejected()
    {
        var app = await NewAppAsync();
        var bad = new
        {
            pages = new[] { new { page_key = "Bad Key", url_pattern = "/", title = "t", purpose = "p" } },
            features = Array.Empty<object>(),
        };
        await ApiAssert.Invalid(await PutMap(api.Client(R.Editor), $"/v1/apps/{app}/maps/1", bad, null, create: true), "pages[0].page_key");
        var duplicate = new
        {
            pages = new[]
            {
                new { page_key = "a", url_pattern = "/", title = "t", purpose = "p" },
                new { page_key = "a", url_pattern = "/b", title = "t", purpose = "p" },
            },
            features = Array.Empty<object>(),
        };
        await ApiAssert.Invalid(await PutMap(api.Client(R.Editor), $"/v1/apps/{app}/maps/1", duplicate, null, create: true), "pages");
        await ApiAssert.Forbidden(await PutMap(api.Client(R.Viewer), $"/v1/apps/{app}/maps/1", MapBody(), null, create: true));
    }

    [Fact]
    public async Task Export_then_import_creates_the_next_draft()
    {
        var seeded = await ApiAssert.Ok(await api.Client(R.Viewer).GetAsync(new Uri($"/v1/apps/{DevSeeder.FixtureAppId}/maps/1", UriKind.Relative)));
        Assert.Equal(13, seeded.GetProperty("pages").GetArrayLength());
        Assert.Equal(3, seeded.GetProperty("forbidden_rules").GetArrayLength());

        var app = await NewAppAsync();
        var imported = await ApiAssert.Ok(await api.Client(R.Editor).PostJson($"/v1/apps/{app}/maps/import",
            JsonSerializer.Deserialize<JsonElement>(seeded.GetRawText())), HttpStatusCode.Created);
        Assert.Equal(1, imported.GetProperty("version").GetInt32());
        Assert.Equal("import", imported.GetProperty("source").GetString());
        Assert.Equal("draft", imported.GetProperty("status").GetString());
        Assert.Equal(13, imported.GetProperty("pages").GetArrayLength());
    }

    [Fact]
    public async Task Another_tenants_maps_are_not_found()
    {
        var client = api.Client(R.Admin);
        await ApiAssert.NotFound(await client.GetAsync(new Uri($"/v1/apps/{api.AppB}/maps", UriKind.Relative)));
        await ApiAssert.NotFound(await PutMap(client, $"/v1/apps/{api.AppB}/maps/1", MapBody(), null, create: true));
        await ApiAssert.NotFound(await client.PostJson($"/v1/apps/{api.AppB}/maps/import", MapBody()));
        var viewerOfB = api.Client(R.Viewer, api.TenantB);
        await ApiAssert.NotFound(await viewerOfB.GetAsync(new Uri($"/v1/apps/{DevSeeder.FixtureAppId}/maps/1", UriKind.Relative)));
    }
}
