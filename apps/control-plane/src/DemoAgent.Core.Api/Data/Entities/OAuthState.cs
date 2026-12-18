namespace DemoAgent.Core.Api.Data.Entities;

/// <summary>A pending CRM OAuth install (core.oauth_states). Only the SHA-256 of the browser's state is stored.</summary>
public sealed class OAuthState
{
    public required Guid Id { get; init; }
    public required Guid TenantId { get; init; }
    public required string Type { get; init; }
    public required string StateHash { get; init; }
    public required string CodeVerifier { get; init; }
    public Guid? CreatedBy { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}
