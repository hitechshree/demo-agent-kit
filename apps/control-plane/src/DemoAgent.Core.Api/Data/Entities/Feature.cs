namespace DemoAgent.Core.Api.Data.Entities;

/// <summary>A capability shown on one or more pages (core.features).</summary>
public sealed class Feature
{
    public required Guid Id { get; init; }
    public required Guid TenantId { get; init; }
    public required Guid MapId { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public string[] TalkingPoints { get; init; } = [];
    public string[] PageKeys { get; init; } = [];
    public string[] Audiences { get; init; } = [];
    public int Priority { get; init; } = 3;
}
