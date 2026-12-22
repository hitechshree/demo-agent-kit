using System.Text.Json;

namespace DemoAgent.Core.Api.Jobs;

/// <summary>
/// A worker's report on a job (status, progress, result). The transport (worker message or internal endpoint) arrives with
/// the explore-worker pool (ADR 0031); <see cref="JobProgressRecorder"/> applies it.
/// </summary>
public sealed record JobUpdate(string Status, JobProgress? Progress, JsonElement? Result, string? Error, Guid? DraftMapId);
