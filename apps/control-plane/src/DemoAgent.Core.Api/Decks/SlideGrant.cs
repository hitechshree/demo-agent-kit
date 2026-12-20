namespace DemoAgent.Core.Api.Decks;

/// <summary>What a verified slide URL grants: one slide of one deck of one tenant (ADR 0032).</summary>
public sealed record SlideGrant(Guid TenantId, Guid DeckId, int SlideIndex);
