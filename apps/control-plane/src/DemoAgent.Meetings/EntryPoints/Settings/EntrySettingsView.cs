namespace DemoAgent.Meetings.EntryPoints.Settings;

/// <summary>
/// GET /v1/meetings/settings. <c>agent_address</c> is the effective invite address (custom or default);
/// <c>slack_enabled</c> and <c>calendar_providers</c> say what this deployment has configured.
/// </summary>
public sealed record EntrySettingsView(
    string? AgentAddress, string? AgentAddressCustom, string? AgentAddressDefault, string? SlackTeamId, Guid? SlackDefaultAppId,
    string SlackTimezone, bool SlackEnabled, IReadOnlyDictionary<string, bool> CalendarProviders);
