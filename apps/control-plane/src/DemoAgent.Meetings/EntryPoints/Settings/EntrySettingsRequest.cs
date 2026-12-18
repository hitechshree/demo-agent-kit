namespace DemoAgent.Meetings.EntryPoints.Settings;

/// <summary>PUT /v1/meetings/settings (admin): empty or null values clear a setting.</summary>
public sealed record EntrySettingsRequest(string? AgentAddress, string? SlackTeamId, Guid? SlackDefaultAppId, string? SlackTimezone);
