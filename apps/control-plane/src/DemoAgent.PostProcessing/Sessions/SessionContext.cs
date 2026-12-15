namespace DemoAgent.PostProcessing.Sessions;

/// <summary>Everything about one finished session that the brief needs, read under the session's tenant (RLS).</summary>
public sealed record SessionContext(
    Guid SessionId,
    Guid TenantId,
    string TenantName,
    string AppName,
    string PersonaName,
    IReadOnlyList<QualificationField> QualificationFields,
    VisitorInfo? Visitor,
    string Channel,
    string Language,
    int? DurationSeconds,
    string? TranscriptRef,
    string? RecordingRef,
    IReadOnlyList<StoredEvent> Events);
