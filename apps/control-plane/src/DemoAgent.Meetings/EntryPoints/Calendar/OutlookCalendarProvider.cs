using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace DemoAgent.Meetings.EntryPoints.Calendar;

/// <summary>
/// Outlook / Microsoft 365 calendars through Microsoft Graph v1.0 (<c>/me/calendarView</c>), written from the public
/// docs without an app registration (none exists; ADR 0034). Delegated scopes <c>Calendars.Read offline_access</c>.
/// Never called by default tests.
/// </summary>
public sealed class OutlookCalendarProvider(HttpClient http, IOptions<MeetingsOptions> options, TimeProvider clock) : ICalendarProvider
{
    public const string ProviderName = "outlook";
    public const string Scope = "offline_access https://graph.microsoft.com/Calendars.Read";
    public const string CalendarViewEndpoint = "https://graph.microsoft.com/v1.0/me/calendarView";
    public const int MaxPages = 5;

    public string Name => ProviderName;

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(options.Value.MicrosoftClientId) && !string.IsNullOrWhiteSpace(options.Value.MicrosoftClientSecret);

    private string Authority => $"https://login.microsoftonline.com/{Uri.EscapeDataString(options.Value.MicrosoftTenant)}/oauth2/v2.0";

    public Uri AuthorizationUrl(string state, Uri redirectUri)
    {
        ArgumentNullException.ThrowIfNull(redirectUri);
        return new Uri(QueryHelpers.AddQueryString(Authority + "/authorize", new Dictionary<string, string?>
        {
            ["client_id"] = options.Value.MicrosoftClientId,
            ["redirect_uri"] = redirectUri.AbsoluteUri,
            ["response_type"] = "code",
            ["response_mode"] = "query",
            ["scope"] = Scope,
            ["state"] = state,
        }));
    }

    public Task<CalendarTokens> ExchangeCodeAsync(string code, Uri redirectUri, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(redirectUri);
        return OAuthHttp.TokenAsync(http, new Uri(Authority + "/token"), new Dictionary<string, string>
        {
            ["client_id"] = options.Value.MicrosoftClientId ?? "",
            ["client_secret"] = options.Value.MicrosoftClientSecret ?? "",
            ["scope"] = Scope,
            ["code"] = code,
            ["redirect_uri"] = redirectUri.AbsoluteUri,
            ["grant_type"] = "authorization_code",
        }, clock.GetUtcNow(), null, ct);
    }

    public Task<CalendarTokens> RefreshAsync(string refreshToken, CancellationToken ct) =>
        OAuthHttp.TokenAsync(http, new Uri(Authority + "/token"), new Dictionary<string, string>
        {
            ["client_id"] = options.Value.MicrosoftClientId ?? "",
            ["client_secret"] = options.Value.MicrosoftClientSecret ?? "",
            ["scope"] = Scope,
            ["refresh_token"] = refreshToken,
            ["grant_type"] = "refresh_token",
        }, clock.GetUtcNow(), refreshToken, ct);

    public async Task<IReadOnlyList<CalendarEventInfo>> ListEventsAsync(string accessToken, DateTimeOffset from, DateTimeOffset to,
        CancellationToken ct)
    {
        var events = new List<CalendarEventInfo>();
        var url = QueryHelpers.AddQueryString(CalendarViewEndpoint, new Dictionary<string, string?>
        {
            ["startDateTime"] = from.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            ["endDateTime"] = to.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            ["$select"] = "id,subject,start,isCancelled,isAllDay,attendees,onlineMeeting,location,body",
            ["$top"] = "100",
        });
        var headers = new Dictionary<string, string> { ["Prefer"] = "outlook.timezone=\"UTC\", outlook.body-content-type=\"text\"" };
        for (var page = 0; page < MaxPages && url is not null; page++)
        {
            using var json = await OAuthHttp.GetJsonAsync(http, new Uri(url), accessToken, headers, ct).ConfigureAwait(false);
            if (json.RootElement.TryGetProperty("value", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                events.AddRange(items.EnumerateArray().Select(Parse).OfType<CalendarEventInfo>());
            }

            // Follow Graph's own next link only.
            var next = OAuthHttp.Text(json.RootElement, "@odata.nextLink");
            url = next is not null && next.StartsWith("https://graph.microsoft.com/", StringComparison.Ordinal) ? next : null;
        }

        return events;
    }

    /// <summary>An event resource (times in UTC per the Prefer header); null for all-day events.</summary>
    public static CalendarEventInfo? Parse(JsonElement item)
    {
        var id = OAuthHttp.Text(item, "id");
        if (id is null || (item.TryGetProperty("isAllDay", out var allDay) && allDay.ValueKind == JsonValueKind.True)
            || !item.TryGetProperty("start", out var start)
            || !DateTime.TryParse(OAuthHttp.Text(start, "dateTime"), CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var startsAt))
        {
            return null;
        }

        var attendees = item.TryGetProperty("attendees", out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray().Select(x => x.TryGetProperty("emailAddress", out var e) ? OAuthHttp.Text(e, "address") : null)
                .OfType<string>().ToList()
            : [];
        var links = new List<string?>
        {
            item.TryGetProperty("onlineMeeting", out var online) ? OAuthHttp.Text(online, "joinUrl") : null,
            item.TryGetProperty("location", out var location) ? OAuthHttp.Text(location, "displayName") : null,
            item.TryGetProperty("body", out var body) ? OAuthHttp.Text(body, "content") : null,
        };
        return new CalendarEventInfo(id, OAuthHttp.Text(item, "subject"), new DateTimeOffset(startsAt, TimeSpan.Zero),
            item.TryGetProperty("isCancelled", out var c) && c.ValueKind == JsonValueKind.True, attendees,
            links.OfType<string>().ToList());
    }
}
