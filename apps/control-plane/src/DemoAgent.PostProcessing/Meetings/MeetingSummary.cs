namespace DemoAgent.PostProcessing.Meetings;

/// <summary>The meeting part of a brief: platform, outcome (<see cref="MeetingOutcomes"/>), time in the call, participants.</summary>
public sealed record MeetingSummary(string? Platform, string Outcome, bool Admitted, int? InCallSeconds,
    IReadOnlyList<ParticipantSummary> Participants);
