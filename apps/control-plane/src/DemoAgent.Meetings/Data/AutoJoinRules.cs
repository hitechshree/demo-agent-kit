namespace DemoAgent.Meetings.Data;

/// <summary>Values of <c>calendar_connections.auto_join_rule</c> (02-database.md).</summary>
public static class AutoJoinRules
{
    /// <summary>Join events whose attendees include the tenant's agent address (default).</summary>
    public const string InvitedAgentAddress = "invited_agent_address";

    /// <summary>Join events with at least one attendee outside the calendar owner's email domain.</summary>
    public const string ExternalAttendees = "external_attendees";

    /// <summary>Never join automatically.</summary>
    public const string Manual = "manual";

    public static readonly IReadOnlySet<string> All =
        new HashSet<string>(StringComparer.Ordinal) { InvitedAgentAddress, ExternalAttendees, Manual };
}
