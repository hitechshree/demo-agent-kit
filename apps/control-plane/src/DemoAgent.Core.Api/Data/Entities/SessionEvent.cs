using System.Text.Json;

namespace DemoAgent.Core.Api.Data.Entities;

/// <summary>One event of a session (core.session_events, partitioned by month on Ts; key is Id + Ts).</summary>
public sealed class SessionEvent
{
    public required Guid Id { get; init; }
    public required Guid TenantId { get; init; }
    public required Guid SessionId { get; init; }
    public string? TurnId { get; init; }
    public required DateTimeOffset Ts { get; init; }
    public required string Type { get; init; }
    public required string Actor { get; init; }
    public required JsonDocument Payload { get; init; }
    public int? LatencyMs { get; init; }
    public string? TraceId { get; init; }
}
