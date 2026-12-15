namespace DemoAgent.PostProcessing.Transcripts;

/// <summary>
/// One final utterance as the worker recorded it (transcript.json <c>turns[]</c> or an <c>utterance.final</c> event):
/// actor is <c>visitor</c>, <c>participant</c> or <c>agent</c>.
/// </summary>
public sealed record RawUtterance(DateTimeOffset Ts, string? TurnId, string Actor, string Text, string? Language, string? SpeakerName);
