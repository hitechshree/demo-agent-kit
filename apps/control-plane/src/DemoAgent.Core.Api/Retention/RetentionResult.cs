namespace DemoAgent.Core.Api.Retention;

/// <summary>Counts of one retention run. <see cref="SkippedSessions"/> kept their rows because an artefact could not be deleted.</summary>
public sealed record RetentionResult(int Tenants, int Sessions, int Artefacts, int SkippedSessions);
