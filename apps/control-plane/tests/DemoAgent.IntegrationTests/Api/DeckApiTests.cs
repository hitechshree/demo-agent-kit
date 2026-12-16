extern alias ingestion;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Core.Api.Seed;
using DemoAgent.Shared.Auth;
using DemoAgent.Shared.Storage;
using ingestion::DemoAgent.Ingestion.Data;
using ingestion::DemoAgent.Ingestion.Slides;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using SkiaSharp;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using R = DemoAgent.Core.Api.Auth.Roles;

namespace DemoAgent.IntegrationTests.Api;

/// <summary>
/// Task 2.4 end to end on PostgreSQL (ADR 0032): upload a PDF deck through Core.Api, render it with the Ingestion job
/// (real PDFium renderer, app role, RLS), then read it as admin, as worker and through the signed slide image URL.
/// </summary>
[Collection(ApiTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class DeckApiTests(ApiFixture api)
{
    private static byte[] Pdf(params string[] pages)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        foreach (var text in pages)
        {
            var page = builder.AddPage(960, 540);
            page.AddText(text, 32, new PdfPoint(40, 400), font);
        }

        return builder.Build();
    }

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

    private NpgsqlDataSource AppDataSource() =>
        NpgsqlDataSource.Create(api.Db.ConnectionFor(DemoAgent.IntegrationTests.Database.Roles.App));

    private DeckRenderJob Job(NpgsqlDataSource dataSource)
    {
        var limits = new SlideLimits();
        return new DeckRenderJob(new NpgsqlDeckStore(dataSource), new FileObjectStore(api.ObjectRoot),
            new SofficeDocumentConverter("soffice-not-installed-" + Guid.NewGuid().ToString("N")[..6], limits,
                NullLogger<SofficeDocumentConverter>.Instance),
#pragma warning disable CA1416 // the test hosts are Windows and Linux
            new PdfiumSlideRenderer(),
#pragma warning restore CA1416
            new SlideTextExtractor(limits), limits, NullLogger<DeckRenderJob>.Instance);
    }

    private async Task<JsonElement> UploadAsync(byte[] bytes, string fileName, Guid? appId = null) =>
        await ApiAssert.Ok(await UploadResponseAsync(bytes, fileName, appId: appId), HttpStatusCode.Created);

    private async Task<HttpResponseMessage> UploadResponseAsync(byte[] bytes, string fileName, string? title = null,
        Guid? appId = null, string role = R.Editor)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "file", fileName);
        if (title is not null)
        {
            form.Add(new StringContent(title), "title");
        }

        if (appId is { } id)
        {
            form.Add(new StringContent(id.ToString()), "app_id");
        }

        return await api.Client(role).PostAsync(new Uri("/v1/decks", UriKind.Relative), form);
    }

    private async Task<Guid> UploadAndRenderAsync(params string[] pages)
    {
        var created = await UploadAsync(Pdf(pages), "Pitch deck.pdf");
        var deckId = created.GetProperty("id").GetGuid();
        await using var dataSource = AppDataSource();
        await Job(dataSource).RunAsync(api.TenantA, deckId, default);
        return deckId;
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
            Channel = "meeting", Status = status, Region = "in", WorkerId = "w-test",
        });
        await db.SaveChangesAsync();
        return id;
    }

    [Fact]
    public async Task Uploaded_pdf_is_rendered_and_served_to_admins_workers_and_the_stage()
    {
        var deckId = await UploadAndRenderAsync("Welcome to Acme", "Pricing overview");
        Assert.Contains(deckId, api.Fakes.DecksQueued);

        var detail = await ApiAssert.Ok(await api.Client(R.Viewer).GetAsync(new Uri($"/v1/decks/{deckId}", UriKind.Relative)));
        var deck = detail.GetProperty("deck");
        Assert.Equal("ready", deck.GetProperty("status").GetString());
        Assert.Equal(2, deck.GetProperty("slide_count").GetInt32());
        Assert.Equal("Pitch deck", deck.GetProperty("title").GetString());
        var slides = detail.GetProperty("slides");
        Assert.Equal("Welcome to Acme", slides[0].GetProperty("title").GetString());
        Assert.Contains("Pricing overview", slides[1].GetProperty("text").GetString(), StringComparison.Ordinal);

        // The stage loads the image anonymously with the signed same-origin URL.
        var url = slides[1].GetProperty("image_url").GetString()!;
        Assert.StartsWith("/v1/slides/", url, StringComparison.Ordinal);
        using var image = await api.Anonymous().GetAsync(new Uri(url, UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, image.StatusCode);
        Assert.Equal("image/png", image.Content.Headers.ContentType?.MediaType);
        using var bitmap = SKBitmap.Decode(await image.Content.ReadAsByteArrayAsync());
        Assert.Equal((1280, 720), (bitmap.Width, bitmap.Height));

        // Tampered or unknown tokens are a bare 404.
        var tampered = url[..^2] + (url[^2] == 'A' ? "BB" : "AA");
        Assert.Equal(HttpStatusCode.NotFound, (await api.Anonymous().GetAsync(new Uri(tampered, UriKind.Relative))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.Anonymous().GetAsync(new Uri("/v1/slides/nope", UriKind.Relative))).StatusCode);

        // Worker: listed (tenant-wide deck) and readable with notes/text for narration.
        var session = await NewSessionAsync(DevSeeder.FixtureAppId);
        var list = await ApiAssert.Ok(await Worker(session).GetAsync(new Uri("/internal/v1/worker/decks", UriKind.Relative)));
        Assert.Contains(list.GetProperty("decks").EnumerateArray(), d => d.GetProperty("id").GetGuid() == deckId);
        var forWorker = await ApiAssert.Ok(await Worker(session).GetAsync(new Uri($"/internal/v1/worker/decks/{deckId}", UriKind.Relative)));
        Assert.Equal(2, forWorker.GetProperty("slides").GetArrayLength());
        Assert.StartsWith("/v1/slides/", forWorker.GetProperty("slides")[0].GetProperty("image_url").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Workers_see_only_ready_decks_of_their_app_and_never_after_the_session_ended()
    {
        var otherApp = Guid.CreateVersion7();
        await using (var db = api.DbA())
        {
            db.TargetApps.Add(new TargetApp
            {
                Id = otherApp, TenantId = api.TenantA, Name = "Other", BaseUrl = "https://other.test",
                UrlAllowlist = ["https://other.test/**"], LoginMethod = "password", CredentialRef = $"tenant/{api.TenantA}/app/{otherApp}/login",
            });
            await db.SaveChangesAsync();
        }

        var scoped = (await UploadAsync(Pdf("Other app"), "other.pdf", appId: otherApp)).GetProperty("id").GetGuid();
        var pending = (await UploadAsync(Pdf("Not rendered"), "pending.pdf")).GetProperty("id").GetGuid();
        var session = await NewSessionAsync(DevSeeder.FixtureAppId);

        await ApiAssert.NotFound(await Worker(session).GetAsync(new Uri($"/internal/v1/worker/decks/{scoped}", UriKind.Relative)));
        await ApiAssert.NotFound(await Worker(session).GetAsync(new Uri($"/internal/v1/worker/decks/{pending}", UriKind.Relative)));
        var ended = await NewSessionAsync(DevSeeder.FixtureAppId, status: "completed");
        Assert.Equal(HttpStatusCode.Conflict,
            (await Worker(ended).GetAsync(new Uri("/internal/v1/worker/decks", UriKind.Relative))).StatusCode);
    }

    [Fact]
    public async Task Other_tenants_never_see_a_deck_or_its_slides()
    {
        var deckId = await UploadAndRenderAsync("Tenant A secret slide");
        await ApiAssert.NotFound(await api.Client(R.Viewer, api.TenantB).GetAsync(new Uri($"/v1/decks/{deckId}", UriKind.Relative)));
        var listB = await ApiAssert.Ok(await api.Client(R.Viewer, api.TenantB).GetAsync(new Uri("/v1/decks", UriKind.Relative)));
        Assert.DoesNotContain(listB.EnumerateArray(), d => d.GetProperty("id").GetGuid() == deckId);

        // An admin of tenant B presenting tenant A's slide URL gets a 404 (the token's tenant differs from the caller's).
        var detail = await ApiAssert.Ok(await api.Client(R.Viewer).GetAsync(new Uri($"/v1/decks/{deckId}", UriKind.Relative)));
        var url = detail.GetProperty("slides")[0].GetProperty("image_url").GetString()!;
        Assert.Equal(HttpStatusCode.NotFound, (await api.Client(R.Viewer, api.TenantB).GetAsync(new Uri(url, UriKind.Relative))).StatusCode);

        // The render store cannot claim another tenant's deck.
        await using var dataSource = AppDataSource();
        Assert.Null(await new NpgsqlDeckStore(dataSource).ClaimAsync(api.TenantB, deckId, default));
    }

    [Fact]
    public async Task Upload_rejects_wrong_types_and_rolls_back_when_the_queue_is_down()
    {
        await ApiAssert.Invalid(await UploadResponseAsync("not a pdf"u8.ToArray(), "deck.pdf"), "file");
        await ApiAssert.Invalid(await UploadResponseAsync(Pdf("x"), "deck.key"), "file");
        await ApiAssert.Forbidden(await UploadResponseAsync(Pdf("x"), "deck.pdf", role: R.Viewer));

        api.Fakes.DeckQueueDown = true;
        try
        {
            var before = await CountDecksAsync();
            var response = await UploadResponseAsync(Pdf("x"), "deck.pdf", title: "Rolled back");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal(before, await CountDecksAsync());
        }
        finally
        {
            api.Fakes.DeckQueueDown = false;
        }
    }

    [Fact]
    public async Task Pptx_without_libreoffice_fails_with_a_message_asking_for_a_pdf()
    {
        var created = await UploadAsync([0x50, 0x4B, 0x03, 0x04, 0, 0, 0, 0], "deck.pptx");
        var deckId = created.GetProperty("id").GetGuid();
        await using var dataSource = AppDataSource();
        await Job(dataSource).RunAsync(api.TenantA, deckId, default);

        var deck = (await ApiAssert.Ok(await api.Client(R.Viewer).GetAsync(new Uri($"/v1/decks/{deckId}", UriKind.Relative))))
            .GetProperty("deck");
        Assert.Equal("error", deck.GetProperty("status").GetString());
        Assert.Equal(SofficeDocumentConverter.Unavailable, deck.GetProperty("last_error").GetString());
    }

    [Fact]
    public async Task Rerender_and_delete_remove_rows_and_objects()
    {
        var deckId = await UploadAndRenderAsync("One", "Two");
        var objects = new FileObjectStore(api.ObjectRoot);
        await using (var image = await objects.GetAsync(DeckKeys.Slide(api.TenantA, deckId, 1), default))
        {
            Assert.NotNull(image);
        }

        var accepted = await api.Client(R.Editor).PostAsync(new Uri($"/v1/decks/{deckId}/render", UriKind.Relative), null);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        await using (var dataSource = AppDataSource())
        {
            await Job(dataSource).RunAsync(api.TenantA, deckId, default);
        }

        Assert.Equal(HttpStatusCode.NoContent,
            (await api.Client(R.Editor).DeleteAsync(new Uri($"/v1/decks/{deckId}", UriKind.Relative))).StatusCode);
        Assert.Null(await objects.GetAsync(DeckKeys.Slide(api.TenantA, deckId, 1), default));
        Assert.Null(await objects.GetAsync(DeckKeys.Source(api.TenantA, deckId, "pdf"), default));
        await ApiAssert.NotFound(await api.Client(R.Viewer).GetAsync(new Uri($"/v1/decks/{deckId}", UriKind.Relative)));
    }

    [Fact]
    public async Task Persona_meeting_slides_option_is_validated_stored_and_given_to_the_worker()
    {
        var deckId = await UploadAndRenderAsync("Opening");
        await using var db = api.DbA();
        var persona = await db.Personas.AsNoTracking().OrderBy(p => p.CreatedAt).FirstAsync();
        var body = new Dictionary<string, object?>
        {
            ["name"] = persona.Name, ["display_title"] = persona.DisplayTitle, ["voice"] = new { provider = "fake" },
            ["qualification_fields"] = Array.Empty<object>(), ["languages"] = persona.Languages,
            ["default_language"] = persona.DefaultLanguage,
            ["meeting_slides"] = new { deck_id = deckId, from_slide = 1, to_slide = 1 },
        };
        var admin = api.Client(R.Admin);
        var saved = await ApiAssert.Ok(await admin.PutJson($"/v1/personas/{persona.Id}", body));
        Assert.Equal(deckId, saved.GetProperty("meeting_slides").GetProperty("deck_id").GetGuid());

        body["meeting_slides"] = new { deck_id = deckId, from_slide = 3, to_slide = 2 };
        await ApiAssert.Invalid(await admin.PutJson($"/v1/personas/{persona.Id}", body), "meeting_slides");
        body["meeting_slides"] = new { deck_id = Guid.CreateVersion7(), from_slide = 1, to_slide = 2 };
        await ApiAssert.Invalid(await admin.PutJson($"/v1/personas/{persona.Id}", body), "meeting_slides.deck_id");

        var session = await NewSessionAsync(DevSeeder.FixtureAppId);
        var context = await ApiAssert.Ok(await Worker(session).GetAsync(new Uri("/internal/v1/worker/session", UriKind.Relative)));
        var option = context.GetProperty("persona").GetProperty("meeting_slides");
        Assert.Equal(deckId, option.GetProperty("deck_id").GetGuid());
        Assert.Equal(1, option.GetProperty("to_slide").GetInt32());

        body["meeting_slides"] = null;
        var cleared = await ApiAssert.Ok(await admin.PutJson($"/v1/personas/{persona.Id}", body));
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("meeting_slides").ValueKind);
    }

    private async Task<int> CountDecksAsync()
    {
        await using var db = api.DbA();
        return await db.Decks.CountAsync();
    }
}
