using DemoAgent.Meetings.Data;

namespace DemoAgent.Meetings.EntryPoints.Calendar;

/// <summary>
/// Whether the agent should join an event under a connection's auto-join rule (02-database.md; task 2.5), and with
/// which link. Pure; the caller handles scheduling.
/// </summary>
public static class AutoJoinDecision
{
    /// <summary>Attendee domains that are rooms or resources, never people.</summary>
    private static readonly string[] ResourceDomains = ["resource.calendar.google.com"];

    /// <summary>The meeting URL to join, or null when the rule does not match or the event has no supported link.</summary>
    public static string? Evaluate(CalendarEventInfo calendarEvent, string rule, string? agentAddress, string? ownerEmail,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(calendarEvent);
        if (calendarEvent.Cancelled || calendarEvent.Start < now - TimeSpan.FromMinutes(1) || !Matches(calendarEvent, rule,
                agentAddress, ownerEmail))
        {
            return null;
        }

        return MeetingLinks.Find(calendarEvent.LinkCandidates);
    }

    public static bool Matches(CalendarEventInfo calendarEvent, string rule, string? agentAddress, string? ownerEmail)
    {
        ArgumentNullException.ThrowIfNull(calendarEvent);
        var attendees = calendarEvent.AttendeeEmails.Select(e => e.Trim()).Where(e => e.Contains('@', StringComparison.Ordinal)).ToList();
        switch (rule)
        {
            case AutoJoinRules.InvitedAgentAddress:
                return !string.IsNullOrWhiteSpace(agentAddress)
                       && attendees.Any(e => e.Equals(agentAddress.Trim(), StringComparison.OrdinalIgnoreCase));
            case AutoJoinRules.ExternalAttendees:
                var ownDomain = Domain(ownerEmail);
                return ownDomain is not null && attendees
                    .Where(e => string.IsNullOrWhiteSpace(agentAddress) || !e.Equals(agentAddress.Trim(), StringComparison.OrdinalIgnoreCase))
                    .Select(Domain).OfType<string>()
                    .Any(d => d != ownDomain && !ResourceDomains.Contains(d, StringComparer.Ordinal));
            default:
                return false;
        }
    }

    private static string? Domain(string? email)
    {
        var at = email?.LastIndexOf('@') ?? -1;
        return email is null || at <= 0 || at == email.Length - 1 ? null : email[(at + 1)..].Trim().ToLowerInvariant();
    }
}
