using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace DemoAgent.Meetings.EntryPoints.Calendar;

/// <summary>
/// Google Calendar API v3, written from the public docs without an OAuth app (none exists; ADR 0034). Scope
/// <c>calendar.events.readonly</c>; offline access for a refresh token; events of the primary calendar expanded into
/// single instances. Never called by default tests.
/// </summary>
public sealed class GoogleCalendarProvider(HttpClient http, IOptions<MeetingsOptions> options, TimeProvider clock) : ICalendarProvider
{
    public const string ProviderName = "google";
    public const string Scope = "https://www.googleapis.com/auth/calendar.events.readonly";
    public static readonly Uri AuthorizeEndpoint = new("https://accounts.google.com/o/oauth2/v2/auth");
    public static readonly Uri TokenEndpoint = new("https://oauth2.googleapis.com/token");
    public const string EventsEndpoint = "https://www.googleapis.com/calendar/v3/calendars/primary/events";
    public const int MaxPages = 5;

    public string Name => ProviderName;

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(options.Value.GoogleClientId) && !string.IsNullOrWhiteSpace(options.Value.GoogleClientSecret);

    public Uri AuthorizationUrl(string state, Uri redirectUri)
    {
        ArgumentNullException.ThrowIfNull(redirectUri);
        return new Uri(QueryHelpers.AddQueryString(AuthorizeEndpoint.AbsoluteUri, new Dictionary<string, string?>
        {
            ["client_id"] = options.Value.GoogleClientId,
            ["redirect_uri"] = redirectUri.AbsoluteUri,
            ["response_type"] = "code",
            ["scope"] = Scope,
            ["access_type"] = "offline",
            ["prompt"] = "consent",
            ["include_granted_scopes"] = "false",
            ["state"] = state,
        }));
    }

    public Task<CalendarTokens> ExchangeCodeAsync(string code, Uri redirectUri, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(redirectUri);
        return OAuthHttp.TokenAsync(http, TokenEndpoint, new Dictionary<string, string>
        {
            ["code"] = code,
            ["client_id"] = options.Value.GoogleClientId ?? "",
            ["client_secret"] = options.Value.GoogleClientSecret ?? "",
            ["redirect_uri"] = redirectUri.AbsoluteUri,
            ["grant_type"] = "authorization_code",
        }, clock.GetUtcNow(), null, ct);
    }

    public Task<CalendarTokens> RefreshAsync(string refreshToken, CancellationToken ct) =>
        OAuthHttp.TokenAsync(http, TokenEndpoint, new Dictionary<string, string>
        {
            ["refresh_token"] = refreshToken,
            ["client_id"] = options.Value.GoogleClientId ?? "",
            ["client_secret"] = options.Value.GoogleClientSecret ?? "",
            ["grant_type"] = "refresh_token",
        }, clock.GetUtcNow(), refreshToken, ct);

    public async Task<IReadOnlyList<CalendarEventInfo>> ListEventsAsync(string accessToken, DateTimeOffset from, DateTimeOffset to,
        CancellationToken ct)
    {
        var events = new List<CalendarEventInfo>();
        string? pageToken = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var query = new Dictionary<string, string?>
            {
                ["timeMin"] = from.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                ["timeMax"] = to.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                ["singleEvents"] = "true",
                ["orderBy"] = "startTime",
                ["showDeleted"] = "true",
                ["maxResults"] = "250",
            };
            if (pageToken is not null)
            {
                query["pageToken"] = pageToken;
            }

            using var json = await OAuthHttp.GetJsonAsync(http, new Uri(QueryHelpers.AddQueryString(EventsEndpoint, query)),
                accessToken, null, ct).ConfigureAwait(false);
            if (json.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                events.AddRange(items.EnumerateArray().Select(Parse).OfType<CalendarEventInfo>());
            }

            pageToken = OAuthHttp.Text(json.RootElement, "nextPageToken");
            if (pageToken is null)
            {
                break;
            }
        }

        return events;
    }

    /// <summary>An event resource; null for all-day events (no <c>start.dateTime</c>) or events without an id.</summary>
    public static CalendarEventInfo? Parse(JsonElement item)
    {
        var id = OAuthHttp.Text(item, "id");
        var start = item.TryGetProperty("start", out var s) ? OAuthHttp.Text(s, "dateTime") : null;
        if (id is null || !DateTimeOffset.TryParse(start, CultureInfo.InvariantCulture, DateTimeStyles.None, out var startsAt))
        {
            return null;
        }

        var attendees = item.TryGetProperty("attendees", out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray().Select(x => OAuthHttp.Text(x, "email")).OfType<string>().ToList()
            : [];
        var links = new List<string>();
        if (item.TryGetProperty("conferenceData", out var conference) && conference.TryGetProperty("entryPoints", out var entries)
            && entries.ValueKind == JsonValueKind.Array)
        {
            links.AddRange(entries.EnumerateArray().Where(e => OAuthHttp.Text(e, "entryPointType") == "video")
                .Select(e => OAuthHttp.Text(e, "uri")).OfType<string>());
        }

        links.AddRange(new[] { OAuthHttp.Text(item, "hangoutLink"), OAuthHttp.Text(item, "location"),
            OAuthHttp.Text(item, "description") }.OfType<string>());
        return new CalendarEventInfo(id, OAuthHttp.Text(item, "summary"), startsAt.ToUniversalTime(),
            OAuthHttp.Text(item, "status") == "cancelled", attendees, links);
    }
}
