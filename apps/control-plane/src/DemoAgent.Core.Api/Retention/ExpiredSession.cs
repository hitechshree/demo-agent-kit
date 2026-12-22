namespace DemoAgent.Core.Api.Retention;

/// <summary>A session past its tenant's retention and the object-store refs of its artefacts (recording, transcript, action log).</summary>
public sealed record ExpiredSession(Guid SessionId, IReadOnlyList<string> ArtefactRefs);
