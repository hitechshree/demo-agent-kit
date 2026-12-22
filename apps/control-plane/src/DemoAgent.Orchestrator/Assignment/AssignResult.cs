using System.Text.Json.Serialization;

namespace DemoAgent.Orchestrator.Assignment;

/// <summary>A worker took the session: what the visitor needs to join the room (wire names fixed for Core.Api).</summary>
public sealed record AssignResult(
    [property: JsonPropertyName("worker_id")] string WorkerId,
    [property: JsonPropertyName("livekit_url")] string LiveKitUrl,
    [property: JsonPropertyName("visitor_token")] string VisitorToken);
