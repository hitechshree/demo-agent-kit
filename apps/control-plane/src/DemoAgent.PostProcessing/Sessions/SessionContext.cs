using DemoAgent.PostProcessing.Meetings;

namespace DemoAgent.PostProcessing.Sessions;

/// <summary>
/// Everything about one finished session that the brief needs, read under the session's tenant (RLS).
/// <see cref="Status"/> and <see cref="WorkerAssigned"/> tell whether a worker ever ran it (meeting bots that end before
/// a worker took the session, ADR 0035); <see cref="Meeting"/> is set for channel <c>meeting</c>.
/// </summary>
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
    IReadOnlyList<StoredEvent> Events,
    string Status = "completed",
    bool WorkerAssigned = true,
    MeetingFacts? Meeting = null)
{
    public const string MeetingChannel = "meeting";

    public bool IsMeeting => Channel == MeetingChannel;
}
