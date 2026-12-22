extern alias ingestion;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Core.Api.Seed;
using DemoAgent.Shared.Auth;
using DemoAgent.Shared.Embeddings;
using ingestion::DemoAgent.Ingestion.Chunking;
using ingestion::DemoAgent.Ingestion.Crawling;
using ingestion::DemoAgent.Ingestion.Data;
using ingestion::DemoAgent.Ingestion.Fetching;
using ingestion::DemoAgent.Ingestion.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using R = DemoAgent.Core.Api.Auth.Roles;

namespace DemoAgent.IntegrationTests.Api;

/// <summary>
/// Task 1.8 end to end on PostgreSQL: upload through Core.Api, ingest with the Ingestion job (app role, RLS, fake
/// embeddings like Core.Api's test default), then <c>POST /v1/knowledge/search</c> as admin and as worker.
/// </summary>
[Collection(ApiTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class KnowledgeSearchApiTests(ApiFixture api)
{
    private const string SearchPath = "/v1/knowledge/search";

    private static string WorkerToken(Guid session, Guid tenant) =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = WorkerTokens.Issuer,
            Audience = WorkerTokens.Audience,
            Expires = DateTime.UtcNow.AddMinutes(5),
            Claims = new Dictionary<string, object>
            {
                ["sub"] = "w-test", ["session_id"] = session.ToString(), ["tenant_id"] = tenant.ToString(), ["scope"] = "worker",
            },
            SigningCredentials = new SigningCredentials(WorkerTokens.SigningKey(ApiFixture.WorkerKey), SecurityAlgorithms.HmacSha256),
        });

    private HttpClient Worker(Guid session, Guid? tenant = null)
    {
        var client = api.Anonymous();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", WorkerToken(session, tenant ?? api.TenantA));
        return client;
    }

    /// <summary>A unique word so results from other tests in the shared database cannot interfere.</summary>
    private static string Marker() => "zq" + Guid.NewGuid().ToString("N")[..10];

    private NpgsqlDataSource AppDataSource()
    {
        var builder = new NpgsqlDataSourceBuilder(api.Db.ConnectionFor(DemoAgent.IntegrationTests.Database.Roles.App));
        builder.UseVector();
        return builder.Build();
    }

    private IngestionJob Job(NpgsqlDataSource dataSource)
    {
        var limits = new IngestionLimits();
        var fetcher = new HttpResourceFetcher(new FetchLimits { AllowPrivateAddresses = true });
        var collector = new DocumentCollector(new SiteCrawler(fetcher), new SitemapReader(fetcher), new FileObjectStore(api.ObjectRoot),
            new UrlPolicy(allowPrivate: true), limits);
        return new IngestionJob(new NpgsqlKnowledgeStore(dataSource), collector, new FakeEmbeddingProvider(1024), new Chunker(), limits,
            NullLogger<IngestionJob>.Instance);
    }

    /// <summary>Uploads a text file through Core.Api and ingests it; returns the source id.</summary>
    private async Task<Guid> UploadAndIngestAsync(string fileName, string text, Guid? appId = null, string role = R.Editor,
        Guid? tenant = null)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(text));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "file", fileName);
        if (appId is { } id)
        {
            form.Add(new StringContent(id.ToString()), "app_id");
        }

        var created = await ApiAssert.Ok(await api.Client(role, tenant).PostAsync(new Uri("/v1/knowledge/upload", UriKind.Relative), form),
            HttpStatusCode.Created);
        var sourceId = created.GetProperty("id").GetGuid();
        await using var dataSource = AppDataSource();
        await Job(dataSource).RunAsync(tenant ?? api.TenantA, sourceId, default);
        return sourceId;
    }

    private async Task<Guid> NewSessionAsync(Guid appId, string status = "live")
    {
        var id = Guid.CreateVersion7();
        await using var db = api.DbA();
        var map = await db.ProductMaps.Where(m => m.AppId == DevSeeder.FixtureAppId && m.Status == "published")
            .OrderByDescending(m => m.Version).FirstAsync();
        var persona = await db.Personas.OrderBy(p => p.CreatedAt).FirstAsync();
        db.Sessions.Add(new Session
        {
            Id = id, TenantId = api.TenantA, AppId = appId, PersonaId = persona.Id, MapVersionId = map.Id,
            Channel = "widget", Status = status, Region = "in", WorkerId = "w-test",
            EndedAt = status == "completed" ? DateTimeOffset.UtcNow : null,
        });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task<Guid> SecondAppAsync()
    {
        var id = Guid.CreateVersion7();
        await using var db = api.DbA();
        db.TargetApps.Add(new TargetApp
        {
            Id = id, TenantId = api.TenantA, Name = "Other app " + id.ToString("N")[..6], BaseUrl = "https://other.test",
            UrlAllowlist = ["https://other.test/**"], LoginMethod = "password", CredentialRef = $"tenant/{api.TenantA}/app/{id}/login",
        });
        await db.SaveChangesAsync();
        return id;
    }

    private static List<JsonElement> Results(JsonElement body) => [.. body.GetProperty("results").EnumerateArray()];

    [Fact]
    public async Task Uploaded_markdown_is_ingested_and_found_by_admin_search()
    {
        var marker = Marker();
        var markdown = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "data", "knowledge", "pricing.md"))
            .Replace("SAML single sign-on", $"SAML single sign-on {marker}", StringComparison.Ordinal);
        var sourceId = await UploadAndIngestAsync("pricing.md", markdown);

        var source = await ApiAssert.Ok(await api.Client(R.Viewer).GetAsync(new Uri($"/v1/knowledge-sources/{sourceId}", UriKind.Relative)));
        Assert.Equal("ready", source.GetProperty("status").GetString());
        Assert.Equal(4, source.GetProperty("chunk_count").GetInt32());

        var body = await ApiAssert.Ok(await api.Client(R.Viewer).PostJson(SearchPath, new { query = $"SAML {marker}", top_k = 3 }));

        var top = Results(body)[0];
        Assert.Equal(sourceId, top.GetProperty("source_id").GetGuid());
        Assert.Contains(marker, top.GetProperty("text").GetString(), StringComparison.Ordinal);
        Assert.Equal(["Acme Ledger pricing", "Enterprise"], top.GetProperty("heading_path").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("en", top.GetProperty("language").GetString());
        Assert.Equal("pricing", top.GetProperty("doc_title").GetString());
        Assert.InRange(top.GetProperty("score").GetDouble(), 0.1, 1.0);
        Assert.True(Results(body).Count <= 3);
    }

    [Fact]
    public async Task Re_ingesting_keeps_unchanged_chunks()
    {
        var sourceId = await UploadAndIngestAsync("faq.txt", $"Unchanged paragraph {Marker()} about exports.");
        var before = await api.Db.ScalarAsync<Guid>($"SELECT id FROM knowledge.chunks WHERE source_id = '{sourceId}'");

        await ApiAssert.Ok(await api.Client(R.Editor).PostAsync(new Uri($"/v1/knowledge-sources/{sourceId}/ingest", UriKind.Relative), null),
            HttpStatusCode.Accepted);
        await using var dataSource = AppDataSource();
        await Job(dataSource).RunAsync(api.TenantA, sourceId, default);

        Assert.Equal(before, await api.Db.ScalarAsync<Guid>($"SELECT id FROM knowledge.chunks WHERE source_id = '{sourceId}'"));
        Assert.Equal("ready", await api.Db.ScalarAsync<string>($"SELECT status FROM knowledge.sources WHERE id = '{sourceId}'"));
    }

    [Fact]
    public async Task Worker_search_is_scoped_to_its_session_app_and_tenant_wide_sources()
    {
        var marker = Marker();
        var otherApp = await SecondAppAsync();
        var fixtureSource = await UploadAndIngestAsync("fixture.txt", $"Fixture app answer {marker} about invoices.", DevSeeder.FixtureAppId);
        var otherSource = await UploadAndIngestAsync("other.txt", $"Other app answer {marker} about invoices.", otherApp);
        var sharedSource = await UploadAndIngestAsync("shared.txt", $"Shared answer {marker} about invoices.");
        var session = await NewSessionAsync(DevSeeder.FixtureAppId);

        var body = await ApiAssert.Ok(await Worker(session).PostJson(SearchPath, new { query = $"{marker} invoices", top_k = 8 }));

        var sources = Results(body).Select(r => r.GetProperty("source_id").GetGuid()).ToList();
        Assert.Contains(fixtureSource, sources);
        Assert.Contains(sharedSource, sources);
        Assert.DoesNotContain(otherSource, sources);

        // The admin console can pick the other app explicitly.
        var admin = await ApiAssert.Ok(await api.Client(R.Viewer).PostJson(SearchPath, new { query = $"{marker} invoices", app_id = otherApp }));
        Assert.Contains(otherSource, Results(admin).Select(r => r.GetProperty("source_id").GetGuid()));
        Assert.DoesNotContain(fixtureSource, Results(admin).Select(r => r.GetProperty("source_id").GetGuid()));
    }

    [Fact]
    public async Task Other_tenants_never_see_the_chunks()
    {
        var marker = Marker();
        var sourceA = await UploadAndIngestAsync("a.txt", $"Tenant A secret {marker} pricing.");

        var body = await ApiAssert.Ok(await api.Client(R.Owner, api.TenantB).PostJson(SearchPath, new { query = $"{marker} pricing" }));
        Assert.DoesNotContain(sourceA, Results(body).Select(r => r.GetProperty("source_id").GetGuid()));

        // A worker token for tenant B naming tenant A's session finds no session (RLS), never A's chunks.
        var session = await NewSessionAsync(DevSeeder.FixtureAppId);
        await ApiAssert.NotFound(await Worker(session, api.TenantB).PostJson(SearchPath, new { query = marker }));

        // The ingestion store cannot claim or write another tenant's source either.
        await using var dataSource = AppDataSource();
        Assert.Null(await new NpgsqlKnowledgeStore(dataSource).ClaimAsync(api.TenantB, sourceA, default));
    }

    [Fact]
    public async Task Search_checks_callers_and_input()
    {
        var anonymous = await api.Anonymous().PostJson(SearchPath, new { query = "pricing" });
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        await ApiAssert.Invalid(await api.Client(R.Viewer).PostJson(SearchPath, new { query = " " }), "query");
        await ApiAssert.Invalid(await api.Client(R.Viewer).PostJson(SearchPath, new { query = "x", top_k = 9 }), "top_k");
        await ApiAssert.Invalid(await api.Client(R.Viewer).PostJson(SearchPath, new { query = new string('x', 501) }), "query");
        await ApiAssert.Invalid(await api.Client(R.Viewer).PostJson(SearchPath, new { query = "x", app_id = api.AppB }), "app_id");

        var session = await NewSessionAsync(DevSeeder.FixtureAppId);
        await ApiAssert.Forbidden(await Worker(session).PostJson(SearchPath, new { query = "x", app_id = api.AppB }));
        var ended = await NewSessionAsync(DevSeeder.FixtureAppId, "completed");
        await ApiAssert.Problem(await Worker(ended).PostJson(SearchPath, new { query = "x" }), HttpStatusCode.Conflict, "conflict");

        // An admin token without a role, or with a worker-looking scope claim, is not a worker.
        await ApiAssert.Forbidden(await api.Client("guest").PostJson(SearchPath, new { query = "x" }));
    }

    [Fact]
    public async Task Ingest_store_marks_errors_and_skips_finished_sources()
    {
        var sourceId = await UploadAndIngestAsync("ok.txt", $"Finished source {Marker()}.");
        await using var dataSource = AppDataSource();
        var store = new NpgsqlKnowledgeStore(dataSource);

        Assert.Null(await store.ClaimAsync(api.TenantA, sourceId, default)); // ready: a duplicate message changes nothing

        await store.FailAsync(api.TenantA, sourceId, new string('e', 900), default);
        Assert.Equal(NpgsqlKnowledgeStore.MaxErrorLength,
            (await api.Db.ScalarAsync<string>($"SELECT last_error FROM knowledge.sources WHERE id = '{sourceId}'"))!.Length);

        // A source deleted while it was being ingested: nothing is written.
        Assert.Null(await store.ReplaceAsync(api.TenantA, Guid.CreateVersion7(), [], [], default));
    }

    [Fact]
    public async Task Broken_upload_ends_in_error_with_a_safe_message()
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent("not a pdf"u8.ToArray());
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "file", "broken.pdf");
        var created = await ApiAssert.Ok(await api.Client(R.Editor).PostAsync(new Uri("/v1/knowledge/upload", UriKind.Relative), form),
            HttpStatusCode.Created);
        var sourceId = created.GetProperty("id").GetGuid();
        await using var dataSource = AppDataSource();

        await Job(dataSource).RunAsync(api.TenantA, sourceId, default);

        var source = await ApiAssert.Ok(await api.Client(R.Viewer).GetAsync(new Uri($"/v1/knowledge-sources/{sourceId}", UriKind.Relative)));
        Assert.Equal("error", source.GetProperty("status").GetString());
        Assert.Equal("The pdf document could not be read.", source.GetProperty("last_error").GetString());
    }
}
