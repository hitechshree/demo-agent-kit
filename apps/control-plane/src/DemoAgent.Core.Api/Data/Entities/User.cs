namespace DemoAgent.Core.Api.Data.Entities;

/// <summary>An admin-console user of a tenant (core.users).</summary>
public sealed class User
{
    public required Guid Id { get; init; }
    public required Guid TenantId { get; init; }
    public required string Email { get; init; }
    public required string DisplayName { get; init; }
    public required string Role { get; init; }
    public string? SsoSubject { get; init; }
    public DateTimeOffset? LastLoginAt { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary><c>invited</c>, <c>active</c> or <c>removed</c> (ADR 0041).</summary>
    public string Status { get; init; } = UserStatuses.Active;
    public DateTimeOffset? InvitedAt { get; init; }
    public DateTimeOffset? RemovedAt { get; init; }
}
