using DemoAgent.Shared.Contracts;

namespace DemoAgent.PostProcessing.Sessions;

/// <summary>A row for <c>core.briefs</c>: the validated brief JSON and how it was made.</summary>
public sealed record StoredBrief(Guid BriefId, Guid SessionId, string BodyJson, LeadScore LeadScore, string Model, string PromptVersion);
