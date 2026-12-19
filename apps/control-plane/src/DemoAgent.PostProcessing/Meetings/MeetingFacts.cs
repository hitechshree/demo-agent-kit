namespace DemoAgent.PostProcessing.Meetings;

/// <summary>
/// What <c>meetings.meeting_bots</c> (the session's latest bot) and <c>meetings.participants</c> say about a meeting
/// session, read under the session's tenant (RLS). <see cref="Status"/> and <see cref="LeaveReason"/> are the stored
/// wire values (ADR 0024).
/// </summary>
public sealed record MeetingFacts(
    string? Platform,
    string? BotName,
    string? Status,
    string? LeaveReason,
    DateTimeOffset? AdmittedAt,
    DateTimeOffset? LeftAt,
    IReadOnlyList<MeetingParticipantRow> Participants)
{
    public static MeetingFacts None { get; } = new(null, null, null, null, null, null, []);
}
