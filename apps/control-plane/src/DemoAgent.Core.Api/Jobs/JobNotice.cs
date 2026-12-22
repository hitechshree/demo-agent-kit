namespace DemoAgent.Core.Api.Jobs;

/// <summary>A job reached a final status: what an alert about it says (ADR 0043). Ids and counts only, no page text.</summary>
public sealed record JobNotice(
    Guid TenantId, Guid AppId, Guid JobId, string Kind, string Status, string? Error, IReadOnlyList<JobAlert> Alerts);
