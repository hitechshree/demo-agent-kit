using DemoAgent.Shared.Contracts;

namespace DemoAgent.PostProcessing.Scoring;

/// <summary>The formula's points, band and plain reasons (at most four).</summary>
public sealed record LeadScoreResult(int Points, LeadScore Band, IReadOnlyList<string> Reasons);
