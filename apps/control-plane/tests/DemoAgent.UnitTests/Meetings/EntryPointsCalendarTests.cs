extern alias meetings;

using System.Net;
using System.Text;
using System.Text.Json;
using meetings::DemoAgent.Meetings;
using meetings::DemoAgent.Meetings.Data;
using meetings::DemoAgent.Meetings.EntryPoints.Calendar;
using meetings::DemoAgent.Meetings.EntryPoints.Widget;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace DemoAgent.UnitTests.Meetings;

/// <summary>Calendar adapters (against stubbed HTTP; never the real providers), auto-join rules and the widget quota.</summary>
public sealed class EntryPointsCalendarTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);
    private const string Agent = "demo@acme.agents.test";
    private const string Owner = "sam@acme.test";

    [Fact]
    public void Same_start_ignores_sub_second_precision_but_sees_a_move()
    {
        var stored = Now.AddTicks(-3);
        Assert.True(CalendarSync.SameStart(stored, Now));
        Assert.True(CalendarSync.SameStart(Now.ToOffset(TimeSpan.FromHours(2)), Now));
        Assert.False(CalendarSync.SameStart(Now, Now.AddMinutes(30)));
    }

    private static readonly IOptions<MeetingsOptions> Configured = Options.Create(new MeetingsOptions
    {
        GoogleClientId = "g-id", GoogleClientSecret = "g-secret", MicrosoftClientId = "m-id", MicrosoftClientSecret = "m-secret",
        MicrosoftTenant = "contoso",
    });

    private static CalendarEventInfo Event(string[] attendees, string[]? links = null, bool cancelled = false, int startMinutes = 60) =>
        new("e1", "Demo", Now.AddMinutes(startMinutes), cancelled, attendees, links ?? ["https://acme.zoom.us/j/1"]);

    [Theory]
    [InlineData(AutoJoinRules.InvitedAgentAddress, new[] { "DEMO@acme.agents.test", "cio@customer.test" }, true)]
    [InlineData(AutoJoinRules.InvitedAgentAddress, new[] { "cio@customer.test" }, false)]
    [InlineData(AutoJoinRules.ExternalAttendees, new[] { "sam@acme.test", "cio@customer.test" }, true)]
    [InlineData(AutoJoinRules.ExternalAttendees, new[] { "sam@acme.test", "kim@ACME.test" }, false)]
    [InlineData(AutoJoinRules.ExternalAttendees, new[] { "sam@acme.test", "demo@acme.agents.test" }, false)]
    [InlineData(AutoJoinRules.ExternalAttendees, new[] { "sam@acme.test", "room1@resource.calendar.google.com" }, false)]
    [InlineData(AutoJoinRules.Manual, new[] { "demo@acme.agents.test" }, false)]
    public void Rules_decide_which_events_get_the_agent(string rule, string[] attendees, bool joins) =>
        Assert.Equal(joins, AutoJoinDecision.Evaluate(Event(attendees), rule, Agent, Owner, Now) is not null);

    [Fact]
    public void Cancelled_started_or_linkless_events_are_skipped()
    {
        Assert.Null(AutoJoinDecision.Evaluate(Event([Agent], cancelled: true), AutoJoinRules.InvitedAgentAddress, Agent, Owner, Now));
        Assert.Null(AutoJoinDecision.Evaluate(Event([Agent], startMinutes: -5), AutoJoinRules.InvitedAgentAddress, Agent, Owner, Now));
        Assert.Null(AutoJoinDecision.Evaluate(Event([Agent], ["call +1 555"]), AutoJoinRules.InvitedAgentAddress, Agent, Owner, Now));
        Assert.Null(AutoJoinDecision.Evaluate(Event([Agent]), AutoJoinRules.InvitedAgentAddress, null, Owner, Now));
        Assert.Null(AutoJoinDecision.Evaluate(Event(["x@other.test"]), AutoJoinRules.ExternalAttendees, Agent, null, Now));
    }

    [Fact]
    public void Links_are_found_in_free_text_and_trimmed()
    {
        Assert.Equal("https://meet.google.com/abc-defg-hij",
            MeetingLinks.Find(["Agenda: see https://docs.test/x", "Join (https://meet.google.com/abc-defg-hij)."]));
        Assert.Equal("https://teams.microsoft.com/l/meetup-join/19%3a1",
            MeetingLinks.Find(["<https://teams.microsoft.com/l/meetup-join/19%3a1>"]));
        Assert.Null(MeetingLinks.Find(["http://zoom.us/j/1", "https://zoom.us.evil.test/j/1"]));
    }

    [Fact]
    public void Google_events_parse_conference_links_and_skip_all_day_events()
    {
        using var doc = JsonDocument.Parse("""
            {"items":[
              {"id":"g1","summary":"Acme demo","status":"confirmed","start":{"dateTime":"2026-12-16T15:00:00+05:30"},
               "attendees":[{"email":"demo@acme.agents.test"},{"self":true}],
               "conferenceData":{"entryPoints":[{"entryPointType":"phone","uri":"tel:+1"},{"entryPointType":"video","uri":"https://meet.google.com/abc-defg-hij"}]}},
              {"id":"g2","summary":"Holiday","start":{"date":"2026-12-25"}},
              {"id":"g3","status":"cancelled","start":{"dateTime":"2026-12-16T12:00:00Z"},"location":"https://acme.zoom.us/j/9"}
            ]}
            """);
        var items = doc.RootElement.GetProperty("items").EnumerateArray().Select(GoogleCalendarProvider.Parse).ToList();
        var first = items[0]!;
        Assert.Equal(("g1", "Acme demo", new DateTimeOffset(2026, 12, 16, 9, 30, 0, TimeSpan.Zero)), (first.Id, first.Title, first.Start));
        Assert.Equal(["demo@acme.agents.test"], first.AttendeeEmails);
        Assert.Equal("https://meet.google.com/abc-defg-hij", MeetingLinks.Find(first.LinkCandidates));
        Assert.Null(items[1]);
        Assert.True(items[2]!.Cancelled);
        Assert.DoesNotContain("zoom", items[2]!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Outlook_events_parse_online_meetings_in_utc()
    {
        using var doc = JsonDocument.Parse("""
            {"value":[
              {"id":"o1","subject":"Call","isCancelled":false,"isAllDay":false,"start":{"dateTime":"2026-12-16T14:00:00.0000000","timeZone":"UTC"},
               "attendees":[{"emailAddress":{"address":"cio@customer.test"}}],
               "onlineMeeting":{"joinUrl":"https://teams.microsoft.com/l/meetup-join/abc"},"body":{"content":"hi"}},
              {"id":"o2","isAllDay":true,"start":{"dateTime":"2026-12-17T00:00:00.0000000"}}
            ]}
            """);
        var items = doc.RootElement.GetProperty("value").EnumerateArray().Select(OutlookCalendarProvider.Parse).ToList();
        Assert.Equal(new DateTimeOffset(2026, 12, 16, 14, 0, 0, TimeSpan.Zero), items[0]!.Start);
        Assert.Equal(["cio@customer.test"], items[0]!.AttendeeEmails);
        Assert.Equal("https://teams.microsoft.com/l/meetup-join/abc", MeetingLinks.Find(items[0]!.LinkCandidates));
        Assert.Null(items[1]);
    }

    [Fact]
    public async Task Google_adapter_builds_consent_url_exchanges_codes_and_pages_events()
    {
        var stub = new Stub(
            (HttpStatusCode.OK, """{"access_token":"at-1","refresh_token":"rt-1","expires_in":3599}"""),
            (HttpStatusCode.OK, """{"items":[{"id":"a","start":{"dateTime":"2026-12-16T11:00:00Z"}}],"nextPageToken":"p2"}"""),
            (HttpStatusCode.OK, """{"items":[{"id":"b","start":{"dateTime":"2026-12-16T12:00:00Z"}}]}"""));
        var google = new GoogleCalendarProvider(new HttpClient(stub), Configured, new Clock(Now));
        Assert.True(google.IsConfigured);
        var consent = QueryHelpers.ParseQuery(google.AuthorizationUrl("st", new Uri("https://console.test/cb")).Query);
        Assert.Equal((GoogleCalendarProvider.Scope, "offline", "st", "g-id"),
            (consent["scope"].ToString(), consent["access_type"].ToString(), consent["state"].ToString(), consent["client_id"].ToString()));

        var tokens = await google.ExchangeCodeAsync("code-1", new Uri("https://console.test/cb"), default);
        Assert.Equal(("at-1", "rt-1", Now.AddSeconds(3599)), (tokens.AccessToken, tokens.RefreshToken, tokens.ExpiresAt));
        Assert.Contains("grant_type=authorization_code", stub.Bodies[0], StringComparison.Ordinal);
        Assert.DoesNotContain("at-1", tokens.ToString(), StringComparison.Ordinal);

        var events = await google.ListEventsAsync("at-1", Now, Now.AddHours(24), default);
        Assert.Equal(["a", "b"], events.Select(e => e.Id));
        Assert.Equal("Bearer at-1", stub.Requests[1].Headers.Authorization?.ToString());
        Assert.Contains("pageToken=p2", stub.Requests[2].RequestUri!.Query, StringComparison.Ordinal);
        Assert.Contains("singleEvents=true", stub.Requests[1].RequestUri!.Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Outlook_adapter_uses_the_tenant_authority_and_follows_only_graph_next_links()
    {
        var stub = new Stub(
            (HttpStatusCode.OK, """{"access_token":"at-2","expires_in":10}"""),
            (HttpStatusCode.OK, """{"value":[],"@odata.nextLink":"https://graph.microsoft.com/v1.0/me/calendarView?$skip=100"}"""),
            (HttpStatusCode.OK, """{"value":[],"@odata.nextLink":"https://evil.test/next"}"""));
        var outlook = new OutlookCalendarProvider(new HttpClient(stub), Configured, new Clock(Now));
        Assert.StartsWith("https://login.microsoftonline.com/contoso/oauth2/v2.0/authorize",
            outlook.AuthorizationUrl("st", new Uri("https://console.test/cb")).AbsoluteUri, StringComparison.Ordinal);

        var refreshed = await outlook.RefreshAsync("rt-old", default);
        Assert.Equal(("rt-old", Now.AddSeconds(60)), (refreshed.RefreshToken, refreshed.ExpiresAt));
        Assert.Equal("https://login.microsoftonline.com/contoso/oauth2/v2.0/token", stub.Requests[0].RequestUri!.AbsoluteUri);

        Assert.Empty(await outlook.ListEventsAsync("at-2", Now, Now.AddHours(1), default));
        Assert.Equal(3, stub.Requests.Count);
        Assert.Contains("outlook.timezone", string.Join(",", stub.Requests[1].Headers.GetValues("Prefer")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Provider_errors_keep_only_short_codes_and_mark_revoked_grants()
    {
        var google = new GoogleCalendarProvider(new HttpClient(new Stub(
            (HttpStatusCode.BadRequest, """{"error":"invalid_grant","error_description":"Token has been expired or revoked."}"""),
            (HttpStatusCode.BadRequest, """{"error":"Bad Request: secret-ish detail"}"""),
            (HttpStatusCode.OK, """{"token_type":"bearer"}"""),
            (HttpStatusCode.Unauthorized, "{}"),
            (HttpStatusCode.InternalServerError, "not json"))), Configured, new Clock(Now));

        var revoked = await Assert.ThrowsAsync<CalendarProviderException>(() => google.RefreshAsync("rt", default));
        Assert.Equal(("invalid_grant", true), (revoked.Code, revoked.Revoked));
        var odd = await Assert.ThrowsAsync<CalendarProviderException>(() => google.RefreshAsync("rt", default));
        Assert.Equal(("http_400", false), (odd.Code, odd.Revoked));
        Assert.Equal("bad_token_response", (await Assert.ThrowsAsync<CalendarProviderException>(() => google.RefreshAsync("rt", default))).Code);
        var unauthorized = await Assert.ThrowsAsync<CalendarProviderException>(() => google.ListEventsAsync("at", Now, Now, default));
        Assert.True(unauthorized.Revoked);
        Assert.Equal("http_500", (await Assert.ThrowsAsync<CalendarProviderException>(() => google.ListEventsAsync("at", Now, Now, default))).Code);
        Assert.False(new GoogleCalendarProvider(new HttpClient(new Stub()), Options.Create(new MeetingsOptions()), TimeProvider.System).IsConfigured);
    }

    [Fact]
    public void Tokens_round_trip_through_the_secret_store_shape()
    {
        var tokens = new CalendarTokens("a", "r", Now);
        Assert.Equal(tokens, CalendarTokens.FromSecret(tokens.ToSecret()));
        Assert.Null(CalendarTokens.FromSecret(new Dictionary<string, string>()));
        Assert.Null(CalendarTokens.FromSecret(null));
    }

    [Fact]
    public async Task Memory_quota_allows_one_take_per_window_and_release()
    {
        var clock = new Clock(Now);
        var quota = new MemoryVisitorDailyQuota(clock);
        Assert.Null(await quota.TryTakeAsync("k", default));
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(TimeSpan.FromHours(23), await quota.TryTakeAsync("k", default));
        await quota.ReleaseAsync("k", default);
        Assert.Null(await quota.TryTakeAsync("k", default));
        clock.Advance(TimeSpan.FromHours(24));
        Assert.Null(await quota.TryTakeAsync("k", default));
        Assert.NotEqual(WidgetMeetingJoin.QuotaKey(Guid.Empty, "visitor-1"), WidgetMeetingJoin.QuotaKey(Guid.Empty, "visitor-2"));
        Assert.DoesNotContain("visitor", WidgetMeetingJoin.QuotaKey(Guid.Empty, "visitor-1"), StringComparison.Ordinal);
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class Stub(params (HttpStatusCode Status, string Body)[] responses) : HttpMessageHandler
    {
        private int _next;

        public List<HttpRequestMessage> Requests { get; } = [];

        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            var (status, body) = responses[_next++];
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}
