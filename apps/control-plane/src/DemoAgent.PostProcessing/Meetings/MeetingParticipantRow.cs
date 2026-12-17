namespace DemoAgent.PostProcessing.Meetings;

/// <summary>
/// One row of <c>meetings.participants</c>. Personal data: the email is only ever used masked (hard rule 12).
/// <see cref="TalkTimeSeconds"/> is the provider-measured talk time (0 when the transport did not report it).
/// </summary>
public sealed record MeetingParticipantRow(string? ProviderParticipantId, string DisplayName, string? Email, bool IsHost,
    int TalkTimeSeconds);
