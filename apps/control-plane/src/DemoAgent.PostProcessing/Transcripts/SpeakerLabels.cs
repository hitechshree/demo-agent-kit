namespace DemoAgent.PostProcessing.Transcripts;

/// <summary>Names used as speaker labels: the persona for the agent and the visitor (or "Buyer") for the buyer.</summary>
public sealed record SpeakerLabels(string AgentName, string? VisitorName);
