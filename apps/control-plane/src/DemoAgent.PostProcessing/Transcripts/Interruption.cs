namespace DemoAgent.PostProcessing.Transcripts;

/// <summary>An <c>utterance.interrupted</c> event: the agent's reply in that turn was cut after <c>SpokenChars</c>.</summary>
public sealed record Interruption(string TurnId, int SpokenChars);
