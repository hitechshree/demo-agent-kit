using System.Text.Json;

namespace DemoAgent.Core.Api.Endpoints;

/// <summary>
/// Everything a worker needs to run one session, read under the session's tenant (RLS) with the worker JWT
/// (ADR 0015). No credential is returned: the worker reads them from the secret store by <c>credential_ref</c>.
/// </summary>
internal sealed record WorkerSessionContext(
    WorkerSessionInfo Session, WorkerAppInfo App, WorkerMapInfo Map, WorkerPersonaInfo Persona, WorkerTenantInfo Tenant);

internal sealed record WorkerSessionInfo(Guid Id, string Channel, string Language, string Status);

internal sealed record WorkerAppInfo(
    Guid Id, string Name, string BaseUrl, string[] UrlAllowlist, string LoginMethod, string[] LoginUrlGlobs, string HomeMarker,
    string ResetMethod, string? ResetHookUrl, int ViewportWidth, int ViewportHeight, int ZoomPercent);

internal sealed record WorkerMapInfo(
    Guid Id, int Version, string? AppSummary, JsonElement SampleData, IReadOnlyList<WorkerPageInfo> Pages, IReadOnlyList<FeatureDto> Features,
    IReadOnlyList<WorkerRuleInfo> ForbiddenRules, IReadOnlyList<WorkerPlaybookInfo> Playbooks);

internal sealed record WorkerPageInfo(string PageKey, string UrlPattern, string Title, string Purpose);

internal sealed record WorkerRuleInfo(Guid Id, string Kind, JsonElement Pattern);

internal sealed record WorkerPlaybookInfo(Guid Id, string Intent, IReadOnlyList<string> TriggerPhrases,
    System.Text.Json.JsonElement Steps, System.Text.Json.JsonElement SuccessCheck,
    System.Text.Json.JsonElement? ParamsSchema, int Version);

internal sealed record WorkerPersonaInfo(
    Guid Id, string Name, string DisplayTitle, string[] Languages, string DefaultLanguage, string Tone, string? Greeting,
    JsonElement? DisclosureText, string? BookingLink, int MaxMinutes, JsonElement QualificationFields, JsonElement Voice,
    WorkerBookingInfo? Booking, Decks.MeetingSlidesOption? MeetingSlides = null);

/// <summary>
/// The persona's <c>book_meeting</c> target (ADR 0026), additive to <c>booking_link</c>: provider is <c>link</c>,
/// <c>hubspot_meetings</c>, <c>calendly</c> or <c>google_calendar</c>; the worker offers <c>url</c> as a link.
/// </summary>
internal sealed record WorkerBookingInfo(string Provider, string Url);

internal sealed record WorkerTenantInfo(string Name, bool RecordingEnabled);

/// <summary>Body of <c>PUT /internal/v1/worker/meeting/participants</c> (ADR 0038).</summary>
internal sealed record WorkerParticipantsUpdate(IReadOnlyList<WorkerParticipant>? Participants);

internal sealed record WorkerParticipant(
    string ProviderParticipantId, string DisplayName, string? Email, bool IsHost, DateTimeOffset FirstSeenAt, int TalkTimeS);
