using System.Text.Json.Serialization;

namespace DemoAgent.Orchestrator.Explore;

/// <summary>An explore worker took the job.</summary>
public sealed record ExploreAssignResult([property: JsonPropertyName("worker_id")] string WorkerId);
