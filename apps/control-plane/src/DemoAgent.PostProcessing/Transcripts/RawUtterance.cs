namespace DemoAgent.PostProcessing.Transcripts;

/// <summary>
/// One final utterance as the worker recorded it (transcript.json <c>turns[]</c> or an <c>utterance.final</c> event):
/// actor is <c>visitor</c>, <c>participant</c> or <c>agent</c>. In meetings the worker may add the provider's
/// <c>participant_id</c> and the utterance's <c>duration_ms</c> (ADR 0035).
/// </summary>
public sealed record RawUtterance(DateTimeOffset Ts, string? TurnId, string Actor, string Text, string? Language, string? SpeakerName,
    string? ParticipantId = null, int? DurationMs = null);
