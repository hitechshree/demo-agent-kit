namespace DemoAgent.Core.Api.Endpoints;

/// <summary>One item of the onboarding checklist (ADR 0033).</summary>
internal sealed record OnboardingStep(string Key, bool Done, DateTimeOffset? DoneAt, string Detail);

/// <summary>
/// GET /v1/apps/{id}/onboarding. <c>live_at</c> is the first time a map of the app was published;
/// <c>time_to_live_s</c> is the wall-clock time from creating the app to that moment (null until then), and
/// <c>elapsed_s</c> the time since the app was created (until <c>live_at</c> once live).
/// </summary>
internal sealed record OnboardingStatus(
    Guid AppId, DateTimeOffset StartedAt, DateTimeOffset? LiveAt, long? TimeToLiveS, long ElapsedS,
    int CompletedSteps, int TotalSteps, IReadOnlyList<OnboardingStep> Steps);

/// <summary>Facts read from existing data; the checklist is derived from them only (nothing is stored).</summary>
internal sealed record OnboardingFacts(
    Guid AppId,
    DateTimeOffset AppCreatedAt,
    string LoginMethod,
    bool HasCredentials,
    DateTimeOffset? CredentialsSetAt,
    DateTimeOffset? FirstPublishedAt,
    DateTimeOffset? FirstPersonaAt,
    int PersonaCount,
    int ReadyKnowledgeSources,
    int KnowledgeSources,
    DateTimeOffset? FirstKnowledgeReadyAt,
    int WidgetOrigins,
    DateTimeOffset? FirstWidgetSessionAt);

/// <summary>Builds the onboarding checklist and the time-to-live tracker from <see cref="OnboardingFacts"/>.</summary>
internal static class OnboardingBuilder
{
    public const string App = "app";
    public const string Credentials = "credentials";
    public const string Map = "map";
    public const string Persona = "persona";
    public const string Knowledge = "knowledge";
    public const string Widget = "widget";

    public static OnboardingStatus Build(OnboardingFacts f, DateTimeOffset now)
    {
        var noLogin = f.LoginMethod == "none";
        var steps = new List<OnboardingStep>
        {
            new(App, true, f.AppCreatedAt, "Target app created."),
            new(Credentials, noLogin || f.HasCredentials, noLogin ? f.AppCreatedAt : f.CredentialsSetAt,
                noLogin ? "The app needs no sign-in." : f.HasCredentials ? "Demo account stored in the secret store." : "No demo account stored yet."),
            new(Map, f.FirstPublishedAt is not null, f.FirstPublishedAt,
                f.FirstPublishedAt is null ? "No product map published yet." : "A product map is published."),
            new(Persona, f.PersonaCount > 0, f.FirstPersonaAt,
                f.PersonaCount > 0 ? $"{f.PersonaCount} persona(s)." : "No persona yet."),
            new(Knowledge, f.ReadyKnowledgeSources > 0, f.FirstKnowledgeReadyAt,
                $"{f.ReadyKnowledgeSources} of {f.KnowledgeSources} knowledge source(s) ready."),
            new(Widget, f.FirstWidgetSessionAt is not null, f.FirstWidgetSessionAt,
                f.FirstWidgetSessionAt is not null ? "The widget started a session."
                : f.WidgetOrigins > 0 ? $"{f.WidgetOrigins} allowed origin(s); waiting for the first widget session."
                : "No allowed widget origin and no widget session yet."),
        };
        var liveAt = f.FirstPublishedAt;
        long? timeToLive = liveAt is { } l ? Seconds(l - f.AppCreatedAt) : null;
        var elapsed = Seconds((liveAt ?? now) - f.AppCreatedAt);
        return new OnboardingStatus(f.AppId, f.AppCreatedAt, liveAt, timeToLive, elapsed,
            steps.Count(s => s.Done), steps.Count, steps);
    }

    private static long Seconds(TimeSpan span) => Math.Max(0, (long)span.TotalSeconds);
}
