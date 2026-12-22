using System.Text.Json;

namespace DemoAgent.Core.Api.Data.Entities;

/// <summary>A CRM, messaging, calendar or webhook connection (core.integrations). Secrets live in the secret store.</summary>
public sealed class Integration
{
    public required Guid Id { get; init; }
    public required Guid TenantId { get; init; }
    public required string Type { get; init; }
    public required JsonDocument Config { get; init; }
    public string? SecretRef { get; init; }
    public string Status { get; init; } = "connected";
    public string? LastError { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
}
