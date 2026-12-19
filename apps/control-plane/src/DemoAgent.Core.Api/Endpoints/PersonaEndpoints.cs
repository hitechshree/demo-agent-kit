using System.Text.Json;
using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Auth;
using DemoAgent.Core.Api.Decks;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Core.Api.Services;
using DemoAgent.Shared.Integrations;
using DemoAgent.Shared.Tenancy;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Endpoints;

internal sealed record PersonaRequest(
    string Name, string DisplayTitle, string? AvatarRef, JsonElement Voice, string[]? Languages, string? DefaultLanguage,
    string? Tone, JsonElement QualificationFields, string? Greeting, JsonElement? DisclosureText, string? BookingLink,
    int? MaxMinutes, string? BookingProvider = null, MeetingSlidesOption? MeetingSlides = null);

internal sealed record PersonaResponse(
    Guid Id, string Name, string DisplayTitle, string? AvatarRef, JsonElement Voice, string[] Languages,
    string DefaultLanguage, string Tone, JsonElement QualificationFields, string? Greeting, JsonElement? DisclosureText,
    string? BookingLink, int MaxMinutes, DateTimeOffset CreatedAt, string BookingProvider,
    MeetingSlidesOption? MeetingSlides = null);

internal sealed record VoicePreviewRequest(string Text, string Language);

internal sealed record VoicePreviewResponse(Uri AudioUrl);

internal sealed class PersonaRequestValidator : AbstractValidator<PersonaRequest>
{
    public PersonaRequestValidator()
    {
        RuleLevelCascadeMode = CascadeMode.Stop;
        RuleFor(r => r.Name).NotEmpty().MaximumLength(60);
        RuleFor(r => r.DisplayTitle).NotEmpty().MaximumLength(120);
        RuleFor(r => r.Voice).Must(Json.IsObject).WithMessage("voice must be an object.")
            .Must((r, v) => PersonaVoices.AreValid(v, r.Languages))
            .WithMessage("voice.voices must map persona languages to voice ids (letters, digits, _ . : -).");
        RuleFor(r => r.QualificationFields).Must(Json.IsArray).WithMessage("qualification_fields must be an array.");
        RuleForEach(r => r.Languages).Matches(Validation.LanguagePattern);
        RuleFor(r => r.DefaultLanguage).Matches(Validation.LanguagePattern)
            .Must((r, d) => d is null || r.Languages is null || r.Languages.Contains(d))
            .WithMessage("default_language must be one of languages.");
        RuleFor(r => r.Tone).Must(t => t is null || Validation.Tones.Contains(t))
            .WithMessage("tone must be friendly_professional, formal or casual.");
        RuleFor(r => r.Greeting).MaximumLength(500);
        RuleFor(r => r.BookingProvider).Must(p => p is null || BookingProviders.All.Contains(p))
            .WithMessage("booking_provider must be link, hubspot_meetings, calendly or google_calendar.");
        RuleFor(r => r.BookingLink).Must(Validation.IsHttpUrl!).When(r => r.BookingLink is not null && r.BookingProvider is null or BookingProviders.Link)
            .WithMessage("booking_link must be an http(s) URL.");
        RuleFor(r => r.BookingLink)
            .Must((r, link) => BookingProviders.IsValidLink(r.BookingProvider!, link))
            .When(r => r.BookingProvider is not null && r.BookingProvider != BookingProviders.Link && BookingProviders.All.Contains(r.BookingProvider))
            .WithMessage("booking_link must be an https link of the chosen booking_provider (meetings.hubspot.com, calendly.com, calendar.app.google).");
        RuleFor(r => r.MaxMinutes).InclusiveBetween(1, 120);
        RuleFor(r => r.MeetingSlides!).Must(o => o.DeckId != Guid.Empty && o.FromSlide >= 1 && o.ToSlide >= o.FromSlide
                && o.ToSlide - o.FromSlide < MeetingSlidesOption.MaxSlides)
            .When(r => r.MeetingSlides is not null)
            .WithMessage($"meeting_slides needs a deck_id and 1 <= from_slide <= to_slide, at most {MeetingSlidesOption.MaxSlides} slides.");
    }
}

internal sealed class VoicePreviewRequestValidator : AbstractValidator<VoicePreviewRequest>
{
    public VoicePreviewRequestValidator()
    {
        RuleLevelCascadeMode = CascadeMode.Stop;
        RuleFor(r => r.Text).NotEmpty().MaximumLength(300);
        RuleFor(r => r.Language).NotEmpty().Matches(Validation.LanguagePattern);
    }
}

/// <summary>CRUD /v1/personas and voice preview (03-api.md section 4.3). Reads: viewer; writes: admin.</summary>
internal static class PersonaEndpoints
{
    public static RouteGroupBuilder MapPersonas(this RouteGroupBuilder v1)
    {
        var group = v1.MapGroup("/personas").WithTags("Personas");
        group.MapGet("", ListAsync).RequireAuthorization(Roles.Viewer);
        group.MapGet("/{id:guid}", GetAsync).RequireAuthorization(Roles.Viewer);
        group.MapPost("", CreateAsync).RequireAuthorization(Roles.Admin).AddEndpointFilter<ValidationFilter<PersonaRequest>>();
        group.MapPut("/{id:guid}", UpdateAsync).RequireAuthorization(Roles.Admin)
            .AddEndpointFilter<ValidationFilter<PersonaRequest>>();
        group.MapDelete("/{id:guid}", DeleteAsync).RequireAuthorization(Roles.Admin);
        group.MapPost("/{id:guid}/preview-voice", PreviewVoiceAsync).RequireAuthorization(Roles.Editor)
            .AddEndpointFilter<ValidationFilter<VoicePreviewRequest>>();
        return group;
    }

    private static async Task<IResult> ListAsync(DemoAgentDb db, CancellationToken ct)
    {
        var personas = await db.Personas.AsNoTracking().OrderBy(p => p.CreatedAt).ToListAsync(ct).ConfigureAwait(false);
        return Results.Ok(personas.Select(ToResponse));
    }

    private static async Task<IResult> GetAsync(Guid id, DemoAgentDb db, CancellationToken ct) =>
        Results.Ok(ToResponse(await FindAsync(db, id, ct).ConfigureAwait(false)));

    private static async Task<IResult> CreateAsync(PersonaRequest body, DemoAgentDb db, ITenantContext tenant,
        CancellationToken ct)
    {
        await EnsureDeckAsync(db, body.MeetingSlides, ct).ConfigureAwait(false);
        var persona = ToEntity(body, Guid.CreateVersion7(), tenant.Require(), DateTimeOffset.UtcNow);
        db.Personas.Add(persona);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return Results.Created($"/v1/personas/{persona.Id}", ToResponse(persona));
    }

    private static async Task<IResult> UpdateAsync(Guid id, PersonaRequest body, DemoAgentDb db, CancellationToken ct)
    {
        var existing = await FindAsync(db, id, ct, tracked: true).ConfigureAwait(false);
        await EnsureDeckAsync(db, body.MeetingSlides, ct).ConfigureAwait(false);
        var updated = ToEntity(body, existing.Id, existing.TenantId, existing.CreatedAt);
        db.Entry(existing).CurrentValues.SetValues(updated);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return Results.Ok(ToResponse(updated));
    }

    private static async Task<IResult> DeleteAsync(Guid id, DemoAgentDb db, CancellationToken ct)
    {
        var existing = await FindAsync(db, id, ct, tracked: true).ConfigureAwait(false);
        db.Personas.Remove(existing);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> PreviewVoiceAsync(Guid id, VoicePreviewRequest body, DemoAgentDb db,
        IAgentJobs jobs, CancellationToken ct)
    {
        var persona = await FindAsync(db, id, ct).ConfigureAwait(false);
        var url = await jobs.PreviewVoiceAsync(persona, body.Text, body.Language, ct).ConfigureAwait(false);
        return Results.Ok(new VoicePreviewResponse(url));
    }

    /// <summary>The opening deck must be one of the tenant's decks (RLS scopes the lookup).</summary>
    private static async Task EnsureDeckAsync(DemoAgentDb db, MeetingSlidesOption? option, CancellationToken ct)
    {
        if (option is not null && !await db.Decks.AnyAsync(d => d.Id == option.DeckId, ct).ConfigureAwait(false))
        {
            throw ApiException.Validation("meeting_slides.deck_id", "Unknown deck.");
        }
    }

    private static async Task<Persona> FindAsync(DemoAgentDb db, Guid id, CancellationToken ct, bool tracked = false)
    {
        var query = tracked ? db.Personas : db.Personas.AsNoTracking();
        return await query.FirstOrDefaultAsync(p => p.Id == id, ct).ConfigureAwait(false)
            ?? throw ApiException.NotFound("Persona");
    }

    private static Persona ToEntity(PersonaRequest r, Guid id, Guid tenantId, DateTimeOffset createdAt)
    {
        // The default language is always one of the languages (it is the only one when none are listed).
        var languages = r.Languages is { Length: > 0 } list ? list.Distinct().ToArray() : [r.DefaultLanguage ?? "en"];
        return new Persona
        {
            Id = id,
            TenantId = tenantId,
            Name = r.Name,
            DisplayTitle = r.DisplayTitle,
            AvatarRef = r.AvatarRef,
            Voice = Json.Doc(r.Voice),
            Languages = languages,
            DefaultLanguage = r.DefaultLanguage ?? languages[0],
            Tone = r.Tone ?? "friendly_professional",
            QualificationFields = Json.Doc(r.QualificationFields),
            Greeting = r.Greeting,
            DisclosureText = Json.DocOrNull(r.DisclosureText),
            BookingLink = r.BookingLink,
            BookingProvider = r.BookingProvider ?? BookingProviders.Link,
            MaxMinutes = r.MaxMinutes ?? 30,
            MeetingSlides = r.MeetingSlides?.ToDocument(),
            CreatedAt = createdAt,
        };
    }

    private static PersonaResponse ToResponse(Persona p) => new(
        p.Id, p.Name, p.DisplayTitle, p.AvatarRef, Json.El(p.Voice), p.Languages, p.DefaultLanguage, p.Tone,
        Json.El(p.QualificationFields), p.Greeting, Json.ElOrNull(p.DisclosureText), p.BookingLink, p.MaxMinutes,
        p.CreatedAt, p.BookingProvider, MeetingSlidesOption.From(p.MeetingSlides));
}
