using DemoAgent.PostProcessing.Sessions;
using DemoAgent.PostProcessing.Transcripts;

namespace DemoAgent.PostProcessing.Briefs;

/// <summary>Inputs of one brief: the session, its cleaned transcript, and what the worker already recorded.</summary>
public sealed record BriefRequest(
    SessionContext Session,
    IReadOnlyList<TranscriptTurn> Turns,
    IReadOnlyDictionary<string, string?> Qualification,
    IReadOnlyList<string> OpenQuestions)
{
    public int BuyerTurns => Turns.Count(t => t.IsBuyer);
}
