namespace DemoAgent.PostProcessing.Transcripts;

/// <summary>One cleaned transcript turn with a speaker label (persona name, buyer name or participant name).</summary>
public sealed record TranscriptTurn(DateTimeOffset Ts, string Actor, string Speaker, string Text)
{
    public bool IsBuyer => Actor is TranscriptCleaner.VisitorActor or TranscriptCleaner.ParticipantActor;
}
