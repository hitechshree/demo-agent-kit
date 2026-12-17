namespace DemoAgent.Meetings.EntryPoints.Calendar;

/// <summary>
/// A calendar provider (Google Calendar, Microsoft Outlook via Graph) with read-only event scopes (task 2.5). Adapters
/// are written from the providers' public documentation and tested with stub HTTP handlers only; tests use
/// <c>FakeCalendarProvider</c> (hard rule 11; ADR 0034).
/// </summary>
public interface ICalendarProvider
{
    /// <summary><c>google</c> or <c>outlook</c> (calendar_connections.provider).</summary>
    string Name { get; }

    /// <summary>False when the deployment has no OAuth client for this provider.</summary>
    bool IsConfigured { get; }

    Uri AuthorizationUrl(string state, Uri redirectUri);

    Task<CalendarTokens> ExchangeCodeAsync(string code, Uri redirectUri, CancellationToken ct);

    Task<CalendarTokens> RefreshAsync(string refreshToken, CancellationToken ct);

    /// <summary>Timed (not all-day) events starting in [from, to) on the user's primary calendar.</summary>
    Task<IReadOnlyList<CalendarEventInfo>> ListEventsAsync(string accessToken, DateTimeOffset from, DateTimeOffset to,
        CancellationToken ct);
}
