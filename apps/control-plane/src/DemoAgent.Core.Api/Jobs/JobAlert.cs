namespace DemoAgent.Core.Api.Jobs;

/// <summary>An alert raised by a finished job: <c>map_diff</c>, <c>playbook_at_risk</c> or <c>playbook_broken</c>.</summary>
public sealed record JobAlert(string Kind, string Message, string? PlaybookKey = null);
