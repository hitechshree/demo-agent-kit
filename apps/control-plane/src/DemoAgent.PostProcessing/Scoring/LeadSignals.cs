using DemoAgent.PostProcessing.Sessions;

namespace DemoAgent.PostProcessing.Scoring;

/// <summary>What the lead score is computed from (ADR 0019): qualification answers and engagement.</summary>
public sealed record LeadSignals(
    IReadOnlyList<QualificationField> Fields,
    IReadOnlyDictionary<string, string?> Qualification,
    int BuyerTurns,
    int DurationSeconds,
    bool BookedCall,
    bool AskedPricing);
