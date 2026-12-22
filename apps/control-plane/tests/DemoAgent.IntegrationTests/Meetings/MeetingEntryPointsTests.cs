extern alias meetings;

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using DemoAgent.Core.Api.Seed;
using DemoAgent.IntegrationTests.Api;
using DemoAgent.Shared.Contracts;
using meetings::DemoAgent.Meetings.EntryPoints.Calendar;
using meetings::DemoAgent.Meetings.EntryPoints.Slack;
using Microsoft.AspNetCore.WebUtilities;

namespace DemoAgent.IntegrationTests.Meetings;

/// <summary>
/// Task 2.5 end to end on a real database with fakes: admin list, widget "Join my meeting instead", Slack
/// <c>/demo-agent</c> with status updates, settings, and calendar connect + sync + auto-join (ADR 0034).
/// </summary>
[Trait("Category", "Integration")]
[Collection(Database.PostgresTestGroup.Name)]
public sealed class MeetingEntryPointsTests(MeetingsFixture f) : IClassFixture<MeetingsFixture>
{
    private const string Passcode = "EntrySecret42";
    private const string WidgetKey = "pk_test_entrypointsentrypoints01";
    private const string BuyerOrigin = "https://www.buyer-site.test";
    private const string TeamId = "T0ENTRY01";
    private const string ResponseUrl = "https://hooks.slack.com/commands/T0ENTRY01/123/secretpart";

    private static string ZoomUrl() =>
        $"https://acme.zoom.us/j/{Random.Shared.NextInt64(10_000_000_000, 99_999_999_999)}?pwd={Passcode}";

    // ---------- admin list ----------

    [Fact]
    public async Task Bots_are_listed_newest_first_with_source_and_title_for_viewers()
    {
        var created = await ApiAssert.Ok(await f.Client("editor").PostJson("/v1/meetings/bots",
            new { meeting_url = ZoomUrl(), app_id = DevSeeder.FixtureAppId }), HttpStatusCode.Created);
        var id = created.GetProperty("meeting_bot_id").GetGuid();

        var list = await ApiAssert.Ok(await f.Client("viewer").GetAsync("/v1/meetings/bots?limit=5"));
        var first = list.GetProperty("items")[0];
        Assert.Equal(id, first.GetProperty("meeting_bot_id").GetGuid());
        Assert.Equal("api", first.GetProperty("source").GetString());
        Assert.Equal(JsonValueKind.Null, first.GetProperty("title").ValueKind);
        Assert.DoesNotContain(Passcode, list.GetRawText(), StringComparison.Ordinal);
        Assert.True(list.GetProperty("items").GetArrayLength() <= 5);
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.Factory.CreateClient().GetAsync("/v1/meetings/bots")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.Factory.CreateClient().PostAsync("/v1/meetings/bots",
            new StringContent("{}", Encoding.UTF8, "application/json"))).StatusCode);
    }

    // ---------- widget ----------

    [Fact]
    public async Task Widget_join_needs_key_and_origin_and_allows_one_join_per_visitor_per_day()
    {
        await EnableWidgetAsync();
        var visitor = "v-" + Guid.NewGuid().ToString("N")[..12];
        await ApiAssert.Invalid(await WidgetJoinAsync("https://evil.test/j/1", visitor), "meeting_url");

        var url = ZoomUrl();
        var created = await ApiAssert.Ok(await WidgetJoinAsync(url, visitor), HttpStatusCode.Created);
        Assert.Equal("scheduled", created.GetProperty("status").GetString());
        var botId = created.GetProperty("meeting_bot_id").GetGuid();
        Assert.Equal("widget", await f.BotColumnAsync(botId, "source"));
        Assert.Null(await f.BotColumnAsync(botId, "requested_by"));
        Assert.Equal("false", await f.BotColumnAsync(botId, "recording_allowed"));
        Assert.Contains(f.Scheduler.Jobs, j => j.BotId == botId && j.Kind == "join");

        var again = await WidgetJoinAsync(ZoomUrl(), visitor);
        await ApiAssert.Problem(again, HttpStatusCode.TooManyRequests, "rate_limited");
        Assert.True(int.Parse(again.Headers.GetValues("Retry-After").Single(), CultureInfo.InvariantCulture) > 3600);
        await ApiAssert.Ok(await WidgetJoinAsync(ZoomUrl(), "v-" + Guid.NewGuid().ToString("N")[..12]), HttpStatusCode.Created);

        await ApiAssert.Problem(await WidgetJoinAsync(ZoomUrl(), "v-other-origin1", origin: "https://evil.test"),
            HttpStatusCode.Forbidden, "forbidden");
        await ApiAssert.Problem(await WidgetJoinAsync(ZoomUrl(), "v-other-key0001", key: "pk_test_unknownunknownunknown0"),
            HttpStatusCode.Unauthorized, "unauthorized");
        await ApiAssert.Invalid(await WidgetJoinAsync(ZoomUrl(), "x"), "visitor_id");

        // A rejected request does not use up the visitor's join.
        var fresh = "v-" + Guid.NewGuid().ToString("N")[..12];
        await ApiAssert.NotFound(await WidgetJoinAsync(ZoomUrl(), fresh, appId: Guid.CreateVersion7()));
        await ApiAssert.Ok(await WidgetJoinAsync(ZoomUrl(), fresh), HttpStatusCode.Created);
        AssertNotLogged(url);
    }

    // ---------- settings ----------

    [Fact]
    public async Task Settings_default_agent_address_and_admin_only_changes()
    {
        var view = await ApiAssert.Ok(await f.Client("viewer").GetAsync("/v1/meetings/settings"));
        Assert.Equal("demo@internal.agents.demo.test", view.GetProperty("agent_address_default").GetString());
        Assert.True(view.GetProperty("slack_enabled").GetBoolean());
        Assert.True(view.GetProperty("calendar_providers").GetProperty("google").GetBoolean());

        await ApiAssert.Forbidden(await f.Client("editor").PutJson("/v1/meetings/settings", new { slack_timezone = "UTC" }));
        await ApiAssert.Invalid(await f.Client().PutJson("/v1/meetings/settings", new { slack_team_id = "nope" }), "slack_team_id");
        await ApiAssert.Invalid(await f.Client().PutJson("/v1/meetings/settings", new { agent_address = "not-an-email" }), "agent_address");
        await ApiAssert.Invalid(await f.Client().PutJson("/v1/meetings/settings", new { slack_timezone = "Mars/Olympus" }), "slack_timezone");
        await ApiAssert.NotFound(await f.Client().PutJson("/v1/meetings/settings", new { slack_default_app_id = Guid.CreateVersion7() }));
    }

    // ---------- Slack ----------

    [Fact]
    public async Task Slack_join_creates_a_bot_and_posts_status_updates_to_the_response_url()
    {
        await LinkSlackAsync();
        var url = ZoomUrl();
        var reply = await ApiAssert.Ok(await SlackAsync($"join <{url}> app fixture app"));
        Assert.Equal("ephemeral", reply.GetProperty("response_type").GetString());
        Assert.StartsWith("Sending Ava to your Zoom meeting now", reply.GetProperty("text").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Passcode, reply.GetRawText(), StringComparison.Ordinal);

        var botId = Guid.Parse((await f.Db.ScalarAsync<string>(
            "SELECT id::text FROM meetings.meeting_bots WHERE source = 'slack' ORDER BY created_at DESC LIMIT 1"))!);
        Assert.Contains(f.Scheduler.Jobs, j => j.BotId == botId && j.Kind == "join");
        var stored = await f.Db.ScalarAsync<byte[]>($"SELECT target_enc FROM meetings.bot_status_subscriptions WHERE meeting_bot_id = '{botId}'");
        Assert.DoesNotContain("secretpart", Encoding.Latin1.GetString(stored!), StringComparison.Ordinal);

        // The scheduled join runs, then the provider reports the lobby and the call: each change is posted.
        await f.AsTenantAsync(s => s.JoinAsync(botId, default));
        await f.AsTenantAsync(s => s.ApplyProviderStateAsync(botId, MeetingBotState.Waiting_room, null, default));
        await f.AsTenantAsync(s => s.ApplyProviderStateAsync(botId, MeetingBotState.In_call, null, default));
        var posts = f.Slack.Posts.Where(p => p.Url.AbsoluteUri == ResponseUrl).Select(p => p.Text).ToList();
        Assert.Contains("Ava is joining the meeting...", posts);
        Assert.Contains("Ava is in the waiting room. Please admit \"Ava\".", posts);
        Assert.Contains("Ava joined the call.", posts);
        Assert.All(posts, p => Assert.DoesNotContain(Passcode, p, StringComparison.Ordinal));
        Assert.Equal(2, await f.Db.ScalarAsync<int>(
            $"SELECT uses_left FROM meetings.bot_status_subscriptions WHERE meeting_bot_id = '{botId}'"));
        AssertNotLogged(url);
        AssertNotLogged("secretpart");
    }

    [Fact]
    public async Task Slack_schedules_at_a_time_and_explains_problems()
    {
        await LinkSlackAsync();
        var scheduled = (await ApiAssert.Ok(await SlackAsync($"join {ZoomUrl()} at 23:59"))).GetProperty("text").GetString()!;
        Assert.Contains("will join your Zoom meeting at", scheduled, StringComparison.Ordinal);
        Assert.Contains("(UTC)", scheduled, StringComparison.Ordinal);

        Assert.StartsWith("Usage:", (await ApiAssert.Ok(await SlackAsync("help"))).GetProperty("text").GetString(), StringComparison.Ordinal);
        Assert.Contains("Zoom, Microsoft Teams or Google Meet",
            (await ApiAssert.Ok(await SlackAsync("join https://evil.test/x"))).GetProperty("text").GetString(), StringComparison.Ordinal);
        Assert.Equal("I could not find an app with that name.",
            (await ApiAssert.Ok(await SlackAsync($"join {ZoomUrl()} app nothing here"))).GetProperty("text").GetString());
        Assert.Contains("not linked",
            (await ApiAssert.Ok(await SlackAsync("help", team: "T0UNKNOWN"))).GetProperty("text").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Slack_rejects_bad_signatures_stale_requests_and_replays()
    {
        await LinkSlackAsync();
        await ApiAssert.Problem(await SlackAsync("help", signature: "v0=00"), HttpStatusCode.Unauthorized, "unauthorized");
        await ApiAssert.Problem(await SlackAsync("help", at: f.Clock.GetUtcNow().AddMinutes(-6)), HttpStatusCode.Unauthorized, "unauthorized");

        var body = Form("help", TeamId);
        var ts = f.Clock.GetUtcNow().ToUnixTimeSeconds();
        var first = await ApiAssert.Ok(await PostSlackAsync(body, ts, new SlackSignature(MeetingsFixture.SlackSecret).Sign(ts, Encoding.UTF8.GetBytes(body))));
        Assert.StartsWith("Usage:", first.GetProperty("text").GetString(), StringComparison.Ordinal);
        var replay = await ApiAssert.Ok(await PostSlackAsync(body, ts, new SlackSignature(MeetingsFixture.SlackSecret).Sign(ts, Encoding.UTF8.GetBytes(body))));
        Assert.Equal("This command was already received.", replay.GetProperty("text").GetString());
    }

    // ---------- calendar ----------

    [Fact]
    public async Task Calendar_connect_sync_and_auto_join_for_invited_agent_address()
    {
        var connection = await ConnectGoogleAsync();
        var connectionId = connection.GetProperty("id").GetGuid();
        Assert.True(connection.GetProperty("mine").GetBoolean());
        Assert.Equal("invited_agent_address", connection.GetProperty("auto_join_rule").GetString());
        Assert.DoesNotContain("access-", connection.GetRawText(), StringComparison.Ordinal);
        var tokenRef = await f.Db.ScalarAsync<string>($"SELECT token_ref FROM meetings.calendar_connections WHERE id = '{connectionId}'");
        Assert.Contains(tokenRef!, await File.ReadAllTextAsync(f.VaultPath), StringComparison.Ordinal);

        var now = f.Clock.GetUtcNow();
        var invitedUrl = ZoomUrl();
        f.Google.Events =
        [
            Event("evt-invited", "Acme demo", now.AddHours(2), ["buyer@acme.test", "demo@internal.agents.demo.test"],
                [$"Join: {invitedUrl}."]),
            Event("evt-not-invited", "Internal sync", now.AddHours(3), ["colleague@local.test"], [ZoomUrl()]),
            Event("evt-no-link", "Phone call", now.AddHours(4), ["demo@internal.agents.demo.test"], ["call me"]),
        ];
        var result = await SyncAsync(connectionId);
        Assert.Equal((3, 1, 0), (result.GetProperty("events").GetInt32(), result.GetProperty("scheduled").GetInt32(),
            result.GetProperty("cancelled").GetInt32()));
        var botId = await EventBotAsync(connectionId, "evt-invited");
        Assert.Equal("calendar|Acme demo|scheduled", await f.Db.ScalarAsync<string>(
            $"SELECT source || '|' || title || '|' || status FROM meetings.meeting_bots WHERE id = '{botId}'"));
        Assert.Equal(DevSeeder.AdminUserId.ToString(), await f.BotColumnAsync(botId, "requested_by"));
        Assert.Equal(now.AddHours(2).ToUnixTimeSeconds(), await f.Db.ScalarAsync<long>(
            $"SELECT floor(extract(epoch FROM scheduled_join_at))::bigint FROM meetings.meeting_bots WHERE id = '{botId}'"));

        // Idempotent: a second sync makes no new bot.
        Assert.Equal(0, (await SyncAsync(connectionId)).GetProperty("scheduled").GetInt32());

        // Moved: the waiting bot is cancelled and a new one scheduled. Then cancelled: the new bot is cancelled too.
        f.Google.Events = [Event("evt-invited", "Acme demo", now.AddHours(5), ["demo@internal.agents.demo.test"], [invitedUrl])];
        var moved = await SyncAsync(connectionId);
        Assert.Equal((1, 1), (moved.GetProperty("scheduled").GetInt32(), moved.GetProperty("cancelled").GetInt32()));
        Assert.Equal("left|cancelled", await f.Db.ScalarAsync<string>(
            $"SELECT status || '|' || leave_reason FROM meetings.meeting_bots WHERE id = '{botId}'"));
        var movedBot = await EventBotAsync(connectionId, "evt-invited");
        Assert.NotEqual(botId, movedBot);
        f.Google.Events = [];
        Assert.Equal(1, (await SyncAsync(connectionId)).GetProperty("cancelled").GetInt32());
        Assert.Equal("left", await f.BotColumnAsync(movedBot, "status"));
        AssertNotLogged(invitedUrl);
    }

    [Fact]
    public async Task Calendar_external_attendees_rule_token_refresh_revocation_and_removal()
    {
        var connectionId = (await ConnectGoogleAsync(provider: "outlook")).GetProperty("id").GetGuid();
        var patched = await ApiAssert.Ok(await f.Client("editor").PatchAsync($"/v1/meetings/calendar/connections/{connectionId}",
            JsonBody(new { auto_join_rule = "external_attendees", app_id = DevSeeder.FixtureAppId })));
        Assert.Equal("external_attendees", patched.GetProperty("auto_join_rule").GetString());
        await ApiAssert.Invalid(await f.Client("editor").PatchAsync($"/v1/meetings/calendar/connections/{connectionId}",
            JsonBody(new { auto_join_rule = "always" })), "auto_join_rule");

        var now = f.Clock.GetUtcNow();
        f.Outlook.Events =
        [
            Event("o-ext", "Customer call", now.AddHours(1), ["admin@local.test", "cio@customer.test"], ["https://teams.microsoft.com/l/meetup-join/abc"]),
            Event("o-int", "Standup", now.AddHours(1), ["admin@local.test", "dev@local.test"], ["https://meet.google.com/abc-defg-hij"]),
        ];
        Assert.Equal(1, (await SyncAsync(connectionId)).GetProperty("scheduled").GetInt32());

        // Expired access token: refreshed through the provider before listing.
        f.Clock.Advance(TimeSpan.FromHours(2));
        f.Outlook.Events = [];
        var refreshesBefore = f.Outlook.Refreshes;
        await SyncAsync(connectionId);
        Assert.Equal(refreshesBefore + 1, f.Outlook.Refreshes);

        f.Outlook.Failure = new CalendarProviderException("invalid_grant", revoked: true);
        f.Clock.Advance(TimeSpan.FromHours(2));
        var revoked = await SyncAsync(connectionId);
        Assert.Equal("revoked", revoked.GetProperty("status").GetString());
        f.Outlook.Failure = null;
        var listed = await ApiAssert.Ok(await f.Client("viewer").GetAsync("/v1/meetings/calendar/connections"));
        Assert.Contains(listed.EnumerateArray(), c => c.GetProperty("id").GetGuid() == connectionId
                                                       && c.GetProperty("last_error").GetString() == "invalid_grant");

        // Another editor may not change it; the owner may remove it, which wipes the stored tokens.
        await ApiAssert.Forbidden(await f.Client("editor", subject: DevSeeder.OwnerUserId).DeleteAsync(
            $"/v1/meetings/calendar/connections/{connectionId}"));
        var tokenRef = await f.Db.ScalarAsync<string>($"SELECT token_ref FROM meetings.calendar_connections WHERE id = '{connectionId}'");
        Assert.Equal(HttpStatusCode.NoContent, (await f.Client("editor").DeleteAsync($"/v1/meetings/calendar/connections/{connectionId}")).StatusCode);
        using var vault = JsonDocument.Parse(await File.ReadAllTextAsync(f.VaultPath));
        Assert.Empty(vault.RootElement.GetProperty(tokenRef!).EnumerateObject());
    }

    [Fact]
    public async Task Calendar_state_is_bound_to_the_user_and_providers_must_be_known()
    {
        var authorize = await ApiAssert.Ok(await f.Client("editor").PostJson("/v1/meetings/calendar/authorize", new { provider = "google" }));
        var url = new Uri(authorize.GetProperty("authorization_url").GetString()!);
        var query = QueryHelpers.ParseQuery(url.Query);
        Assert.Equal("https://console.demo.test/meetings/calendar/callback", query["redirect_uri"].ToString());
        var state = query["state"].ToString();

        await ApiAssert.Invalid(await f.Client("editor", subject: DevSeeder.OwnerUserId).PostJson("/v1/meetings/calendar/connections",
            new { code = FakeCalendarProvider.ValidCode, state }), "state");
        await ApiAssert.Invalid(await f.Client("editor").PostJson("/v1/meetings/calendar/connections",
            new { code = FakeCalendarProvider.ValidCode, state = "tampered" }), "state");
        await ApiAssert.Invalid(await f.Client("editor").PostJson("/v1/meetings/calendar/connections",
            new { code = "wrong", state }), "code");
        await ApiAssert.Invalid(await f.Client("editor").PostJson("/v1/meetings/calendar/authorize", new { provider = "yahoo" }), "provider");
        await ApiAssert.Forbidden(await f.Client("viewer").PostJson("/v1/meetings/calendar/authorize", new { provider = "google" }));
    }

    // ---------- helpers ----------

    private static CalendarEventInfo Event(string id, string title, DateTimeOffset start, string[] attendees, string[] links) =>
        new(id, title, start, false, attendees, links);

    private async Task<JsonElement> ConnectGoogleAsync(string provider = "google")
    {
        var authorize = await ApiAssert.Ok(await f.Client("editor").PostJson("/v1/meetings/calendar/authorize", new { provider }));
        var state = QueryHelpers.ParseQuery(new Uri(authorize.GetProperty("authorization_url").GetString()!).Query)["state"].ToString();
        return await ApiAssert.Ok(await f.Client("editor").PostJson("/v1/meetings/calendar/connections",
            new { code = FakeCalendarProvider.ValidCode, state }), HttpStatusCode.Created);
    }

    private async Task<JsonElement> SyncAsync(Guid connectionId) =>
        await ApiAssert.Ok(await f.Client("editor").PostAsync($"/v1/meetings/calendar/connections/{connectionId}/sync", null));

    private async Task<Guid> EventBotAsync(Guid connectionId, string eventId) => Guid.Parse((await f.Db.ScalarAsync<string>(
        $"SELECT meeting_bot_id::text FROM meetings.calendar_events WHERE connection_id = '{connectionId}' AND provider_event_id = '{eventId}'"))!);

    private async Task EnableWidgetAsync() => await f.Db.ScalarAsync<string>(
        $"UPDATE core.tenants SET widget_key = '{WidgetKey}', allowed_widget_origins = '{{{BuyerOrigin}}}' WHERE id = '{f.TenantA}'");

    private async Task LinkSlackAsync() => await ApiAssert.Ok(await f.Client().PutJson("/v1/meetings/settings",
        new { slack_team_id = TeamId, slack_timezone = "UTC" }));

    private Task<HttpResponseMessage> WidgetJoinAsync(string url, string visitor, string origin = BuyerOrigin, string key = WidgetKey,
        Guid? appId = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/meetings/bots")
        {
            Content = JsonBody(new { meeting_url = url, app_id = appId ?? DevSeeder.FixtureAppId, visitor_id = visitor }),
        };
        request.Headers.Add("X-Widget-Key", key);
        request.Headers.Add("Origin", origin);
        return f.Factory.CreateClient().SendAsync(request);
    }

    private static StringContent JsonBody(object body) =>
        new(JsonSerializer.Serialize(body, ApiAssert.Snake), Encoding.UTF8, "application/json");

    private static string Form(string text, string team) =>
        $"team_id={team}&user_id=U1&command=%2Fdemo-agent&text={Uri.EscapeDataString(text)}"
        + $"&response_url={Uri.EscapeDataString(ResponseUrl)}&trigger_id={Guid.NewGuid():N}";

    private Task<HttpResponseMessage> SlackAsync(string text, string team = TeamId, string? signature = null, DateTimeOffset? at = null)
    {
        var body = Form(text, team);
        var ts = (at ?? f.Clock.GetUtcNow()).ToUnixTimeSeconds();
        return PostSlackAsync(body, ts, signature ?? new SlackSignature(MeetingsFixture.SlackSecret).Sign(ts, Encoding.UTF8.GetBytes(body)));
    }

    private Task<HttpResponseMessage> PostSlackAsync(string body, long ts, string signature)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, SlackCommandEndpoint.Path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/x-www-form-urlencoded"),
        };
        request.Headers.Add("X-Slack-Request-Timestamp", ts.ToString(CultureInfo.InvariantCulture));
        request.Headers.Add("X-Slack-Signature", signature);
        return f.Factory.CreateClient().SendAsync(request);
    }

    private void AssertNotLogged(string secret) =>
        Assert.DoesNotContain(f.Logs.Lines, line => line.Contains(secret, StringComparison.Ordinal));
}
