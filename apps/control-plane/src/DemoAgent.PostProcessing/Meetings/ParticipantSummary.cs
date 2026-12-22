namespace DemoAgent.PostProcessing.Meetings;

/// <summary>One participant as the brief shows it: name, masked email, host flag, talk time, turns and questions.</summary>
public sealed record ParticipantSummary(string Name, string? EmailMasked, bool IsHost, int TalkTimeSeconds, int Turns,
    IReadOnlyList<string> Questions);
