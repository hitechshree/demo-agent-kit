namespace DemoAgent.Meetings.Data;

/// <summary>Per-tenant settings of the meeting entry points (meetings.entry_settings, ADR 0034).</summary>
public sealed class EntrySettings
{
    public const string DefaultTimezone = "UTC";

    private EntrySettings()
    {
    }

    public Guid TenantId { get; private set; }

    /// <summary>Invite address of the agent; null = the default <c>demo@&lt;slug&gt;.&lt;MEETING_AGENT_EMAIL_DOMAIN&gt;</c>.</summary>
    public string? AgentAddress { get; private set; }
    public string? SlackTeamId { get; private set; }
    public Guid? SlackDefaultAppId { get; private set; }
    public string SlackTimezone { get; private set; } = DefaultTimezone;
    public DateTimeOffset UpdatedAt { get; private set; }

    public static EntrySettings Create(Guid tenantId) => new() { TenantId = tenantId };

    public void Update(string? agentAddress, string? slackTeamId, Guid? slackDefaultAppId, string slackTimezone, DateTimeOffset now)
    {
        AgentAddress = agentAddress;
        SlackTeamId = slackTeamId;
        SlackDefaultAppId = slackDefaultAppId;
        SlackTimezone = slackTimezone;
        UpdatedAt = now;
    }
}
