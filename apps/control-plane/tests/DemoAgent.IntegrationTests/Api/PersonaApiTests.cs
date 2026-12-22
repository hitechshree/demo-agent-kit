using System.Net;
using DemoAgent.Core.Api.Seed;
using R = DemoAgent.Core.Api.Auth.Roles;

namespace DemoAgent.IntegrationTests.Api;

[Collection(ApiTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class PersonaApiTests(ApiFixture api)
{
    private static object NewPersona(string name = "Mia") => new
    {
        name,
        display_title = "Product guide",
        voice = new { provider = "piper", voice_id = "en_US-amy" },
        languages = new[] { "en", "hi" },
        default_language = "en",
        tone = "formal",
        qualification_fields = new[] { new { key = "team_size", question = "How big is your team?" } },
        greeting = "Hi!",
        max_minutes = 20,
    };

    [Fact]
    public async Task Admin_creates_reads_updates_and_deletes_a_persona()
    {
        var admin = api.Client(R.Admin);
        var created = await ApiAssert.Ok(await admin.PostJson("/v1/personas", NewPersona()), HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        Assert.Equal("formal", created.GetProperty("tone").GetString());
        Assert.Equal("piper", created.GetProperty("voice").GetProperty("provider").GetString());

        var list = await ApiAssert.Ok(await api.Client(R.Viewer).GetAsync(new Uri("/v1/personas", UriKind.Relative)));
        Assert.Contains(list.EnumerateArray(), p => p.GetProperty("id").GetGuid() == id);
        Assert.Contains(list.EnumerateArray(), p => p.GetProperty("id").GetGuid() == DevSeeder.AvaPersonaId);

        var updated = await ApiAssert.Ok(await admin.PutJson($"/v1/personas/{id}", NewPersona("Mira")));
        Assert.Equal("Mira", updated.GetProperty("name").GetString());
        var read = await ApiAssert.Ok(await admin.GetAsync(new Uri($"/v1/personas/{id}", UriKind.Relative)));
        Assert.Equal("Mira", read.GetProperty("name").GetString());

        await ApiAssert.Ok(await admin.DeleteAsync(new Uri($"/v1/personas/{id}", UriKind.Relative)), HttpStatusCode.NoContent);
        await ApiAssert.NotFound(await admin.GetAsync(new Uri($"/v1/personas/{id}", UriKind.Relative)));
    }

    [Fact]
    public async Task Invalid_persona_is_rejected_with_field_errors()
    {
        var admin = api.Client(R.Admin);
        await ApiAssert.Invalid(await admin.PostJson("/v1/personas", new
        {
            name = "", display_title = "x", voice = new { }, qualification_fields = Array.Empty<object>(),
        }), "name");
        await ApiAssert.Invalid(await admin.PostJson("/v1/personas", new
        {
            name = "A", display_title = "x", voice = new { }, qualification_fields = Array.Empty<object>(), tone = "pushy",
        }), "tone");
        await ApiAssert.Invalid(await admin.PostJson("/v1/personas", new
        {
            name = "A", display_title = "x", voice = "nope", qualification_fields = Array.Empty<object>(),
        }), "voice");
    }

    [Fact]
    public async Task Unreadable_body_is_a_validation_problem()
    {
        using var content = new StringContent("{not json", System.Text.Encoding.UTF8, "application/json");
        var response = await api.Client(R.Admin).PostAsync(new Uri("/v1/personas", UriKind.Relative), content);
        await ApiAssert.Problem(response, HttpStatusCode.BadRequest, "validation_failed");
    }

    [Fact]
    public async Task Editor_and_viewer_cannot_change_personas()
    {
        await ApiAssert.Forbidden(await api.Client(R.Editor).PostJson("/v1/personas", NewPersona()));
        await ApiAssert.Forbidden(await api.Client(R.Viewer)
            .DeleteAsync(new Uri($"/v1/personas/{DevSeeder.AvaPersonaId}", UriKind.Relative)));
    }

    [Fact]
    public async Task Another_tenants_persona_is_not_found()
    {
        var admin = api.Client(R.Admin);
        await ApiAssert.NotFound(await admin.GetAsync(new Uri($"/v1/personas/{api.PersonaB}", UriKind.Relative)));
        await ApiAssert.NotFound(await admin.PutJson($"/v1/personas/{api.PersonaB}", NewPersona()));
        await ApiAssert.NotFound(await admin.DeleteAsync(new Uri($"/v1/personas/{api.PersonaB}", UriKind.Relative)));
        var list = await ApiAssert.Ok(await admin.GetAsync(new Uri("/v1/personas", UriKind.Relative)));
        Assert.DoesNotContain(list.EnumerateArray(), p => p.GetProperty("id").GetGuid() == api.PersonaB);
    }

    [Fact]
    public async Task Voice_preview_returns_an_audio_url()
    {
        var body = await ApiAssert.Ok(await api.Client(R.Editor).PostJson(
            $"/v1/personas/{DevSeeder.AvaPersonaId}/preview-voice", new { text = "Namaste", language = "hi" }));
        Assert.Equal("https://media.test/preview.wav", body.GetProperty("audio_url").GetString());
        await ApiAssert.Invalid(await api.Client(R.Editor).PostJson(
            $"/v1/personas/{DevSeeder.AvaPersonaId}/preview-voice", new { text = "", language = "hi" }), "text");
    }
}
