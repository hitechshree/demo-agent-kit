using System.Text.Json;

namespace DemoAgent.Core.Api.Data.Entities;

/// <summary>Agent name, voice, tone, languages and qualification questions (core.personas).</summary>
public sealed class Persona
{
    public required Guid Id { get; init; }
    public required Guid TenantId { get; init; }
    public required string Name { get; init; }
    public required string DisplayTitle { get; init; }
    public string? AvatarRef { get; init; }
    public required JsonDocument Voice { get; init; }
    public string[] Languages { get; init; } = ["en"];
    public string DefaultLanguage { get; init; } = "en";
    public string Tone { get; init; } = "friendly_professional";
    public required JsonDocument QualificationFields { get; init; }
    public string? Greeting { get; init; }
    public JsonDocument? DisclosureText { get; init; }
    public string? BookingLink { get; init; }
    public string BookingProvider { get; init; } = "link";
    public int MaxMinutes { get; init; } = 30;

    /// <summary>"Start meetings with slides N..M" (ADR 0032): <c>{deck_id, from_slide, to_slide}</c>, 1-based inclusive.</summary>
    public JsonDocument? MeetingSlides { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}
