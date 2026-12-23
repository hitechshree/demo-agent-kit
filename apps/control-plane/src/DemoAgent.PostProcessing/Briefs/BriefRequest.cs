using DemoAgent.PostProcessing.Meetings;
using DemoAgent.PostProcessing.Sessions;
using DemoAgent.PostProcessing.Transcripts;

namespace DemoAgent.PostProcessing.Briefs;

/// <summary>
/// Inputs of one brief: the session, its cleaned transcript, what the worker already recorded and, for meeting
/// sessions, the meeting outcome and participants (ADR 0035).
/// </summary>
public sealed record BriefRequest(
    SessionContext Session,
    IReadOnlyList<TranscriptTurn> Turns,
    IReadOnlyDictionary<string, string?> Qualification,
    IReadOnlyList<string> OpenQuestions,
    MeetingSummary? Meeting = null,
    bool MaskTranscriptPii = true)
{
    public int BuyerTurns => Turns.Count(t => t.IsBuyer);

    /// <summary>Prompt template version: the meeting default for meeting sessions, else the widget/link default.</summary>
    public string PromptVersion => Meeting is null ? BriefPrompt.Version : BriefPrompt.MeetingVersion;
}
