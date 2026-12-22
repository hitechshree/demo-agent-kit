namespace DemoAgent.Shared.Integrations;

/// <summary>
/// Where a persona's <c>book_meeting</c> link points (ADR 0026). Each provider accepts only its own https hosts, so a
/// persona cannot be set to offer buyers an arbitrary site under a provider's name.
/// </summary>
public static class BookingProviders
{
    public const string Link = "link";
    public const string HubSpotMeetings = "hubspot_meetings";
    public const string Calendly = "calendly";
    public const string GoogleCalendar = "google_calendar";

    public static readonly IReadOnlyList<string> All = [Link, HubSpotMeetings, Calendly, GoogleCalendar];

    /// <summary>True when <paramref name="url"/> is an https URL (no user info) that belongs to <paramref name="provider"/>.</summary>
    public static bool IsValidLink(string provider, string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(uri.UserInfo) || !uri.IsDefaultPort)
        {
            return false;
        }

        var host = uri.IdnHost.ToLowerInvariant();
        var path = uri.AbsolutePath;
        return provider switch
        {
            Link => host.Contains('.', StringComparison.Ordinal),
            // meetings.hubspot.com/<user> and the EU data centre meetings-eu1.hubspot.com/<user>
            HubSpotMeetings => (host == "meetings.hubspot.com" || (host.StartsWith("meetings-", StringComparison.Ordinal)
                && host.EndsWith(".hubspot.com", StringComparison.Ordinal))) && path.Length > 1,
            Calendly => host == "calendly.com" && path.Length > 1,
            // Appointment schedules: calendar.app.google/<id> or calendar.google.com/calendar/appointments/...
            GoogleCalendar => (host == "calendar.app.google" && path.Length > 1)
                || (host == "calendar.google.com" && path.StartsWith("/calendar/appointments/", StringComparison.Ordinal)),
            _ => false,
        };
    }
}
