using DemoAgent.PostProcessing.Sessions;
using DemoAgent.Shared.Contracts;

namespace DemoAgent.PostProcessing.Briefs;

/// <summary>A finished brief: the row to store, the typed contract record for rendering, and the draft it came from.</summary>
public sealed record BriefResult(StoredBrief Stored, Brief Brief, BriefDraft Draft);
