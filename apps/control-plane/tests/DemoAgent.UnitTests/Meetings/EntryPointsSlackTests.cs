extern alias meetings;

using System.Net;
using System.Text;
using DemoAgent.Shared.Contracts;
using meetings::DemoAgent.Meetings.EntryPoints;
using meetings::DemoAgent.Meetings.EntryPoints.Slack;

namespace DemoAgent.UnitTests.Meetings;

/// <summary>Slack slash command pieces (task 2.5, ADR 0034).</summary>
public sealed class EntryPointsSlackTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);
    private static readonly byte[] Body = Encoding.UTF8.GetBytes("team_id=T1&text=join+https%3A%2F%2Fzoom.us%2Fj%2F1");

    [Fact]
    public void Signature_is_v0_hex_hmac_over_version_timestamp_and_body()
    {
        // Slack's documented example: secret 8f742231b10e8888abcd99yyyzzz85a5, timestamp 1531420618.
        var body = "token=xyzz0WbapA4vBCDEFasx0q6G&team_id=T1DC2JH3J&team_domain=testteamnow&channel_id=G8PSS9T3V&channel_name=foobar&user_id=U2CERLKJA&user_name=roadrunner&command=%2Fwebhook-collect&text=&response_url=https%3A%2F%2Fhooks.slack.com%2Fcommands%2FT1DC2JH3J%2F397700885554%2F96rGlfmibIGlgcZRskXaIFfN&trigger_id=398738663015.47445629121.803a0bc887a14d10d2c447fce8b6703c";
        var signature = new SlackSignature("8f742231b10e8888abcd99yyyzzz85a5");
        Assert.Equal("v0=a2114d57b48eac39b9ad189dd8316235a7b4a8d21a10bd27519666489c69b503",
            signature.Sign(1531420618, Encoding.UTF8.GetBytes(body)));
    }

    [Fact]
    public void Verify_checks_signature_window_and_format()
    {
        var signature = new SlackSignature("secret");
        var ts = Now.ToUnixTimeSeconds();
        var valid = signature.Sign(ts, Body);
        Assert.Equal(SlackCheck.Valid, signature.Verify(ts.ToString(System.Globalization.CultureInfo.InvariantCulture), valid, Body, Now));
        Assert.Equal(SlackCheck.Valid, signature.Verify((ts - 299).ToString(System.Globalization.CultureInfo.InvariantCulture),
            signature.Sign(ts - 299, Body), Body, Now));
        Assert.Equal(SlackCheck.Stale, signature.Verify((ts - 301).ToString(System.Globalization.CultureInfo.InvariantCulture),
            signature.Sign(ts - 301, Body), Body, Now));
        Assert.Equal(SlackCheck.Stale, signature.Verify((ts + 301).ToString(System.Globalization.CultureInfo.InvariantCulture),
            signature.Sign(ts + 301, Body), Body, Now));
        Assert.Equal(SlackCheck.BadSignature, signature.Verify(ts.ToString(System.Globalization.CultureInfo.InvariantCulture),
            new SlackSignature("other").Sign(ts, Body), Body, Now));
        Assert.Equal(SlackCheck.BadSignature, signature.Verify(ts.ToString(System.Globalization.CultureInfo.InvariantCulture),
            valid, Encoding.UTF8.GetBytes("tampered"), Now));
        Assert.Equal(SlackCheck.Malformed, signature.Verify("abc", valid, Body, Now));
        Assert.Equal(SlackCheck.Malformed, signature.Verify("1", null, Body, Now));
        Assert.Equal(SlackCheck.Malformed, signature.Verify("1", new string('a', 101), Body, Now));
        Assert.Throws<ArgumentException>(() => new SlackSignature(" "));
    }

    [Theory]
    [InlineData("", "help", null, null, null)]
    [InlineData("help", "help", null, null, null)]
    [InlineData("join https://zoom.us/j/1", "join", "https://zoom.us/j/1", null, null)]
    [InlineData("JOIN <https://zoom.us/j/1|zoom.us/j/1> at 9:05", "join", "https://zoom.us/j/1", "09:05", null)]
    [InlineData("join <https://zoom.us/j/1> app Fixture App at 14:30", "join", "https://zoom.us/j/1", "14:30", "Fixture App")]
    [InlineData("join https://zoom.us/j/1 at 14:30 app Sales CRM", "join", "https://zoom.us/j/1", "14:30", "Sales CRM")]
    public void Parse_reads_the_command(string text, string verb, string? url, string? at, string? app)
    {
        var command = SlackCommand.Parse(text);
        Assert.Null(command.Error);
        Assert.Equal(verb, command.Verb);
        Assert.Equal(url, command.MeetingUrl);
        Assert.Equal(at, command.At?.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(app, command.AppName);
    }

    [Theory]
    [InlineData("leave now", "Unknown command")]
    [InlineData("join", "add the meeting link")]
    [InlineData("join https://zoom.us/j/1 at 25:00", "is not a time")]
    [InlineData("join https://zoom.us/j/1 please", "did not understand")]
    [InlineData("join https://zoom.us/j/1 app", "did not understand")]
    public void Parse_explains_errors(string text, string message)
    {
        var command = SlackCommand.Parse(text);
        Assert.Contains(message, command.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("pwd", command.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ToString_never_shows_the_url()
    {
        Assert.DoesNotContain("zoom", SlackCommand.Parse("join https://zoom.us/j/1?pwd=x").ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("hooks", new SlackRequest("T1", "U1", "join x", "https://hooks.slack.com/x").ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Times_are_today_or_tomorrow_in_the_workspace_zone()
    {
        var utc = SlackSchedule.Zone("UTC");
        Assert.Equal(new DateTimeOffset(2026, 12, 16, 14, 30, 0, TimeSpan.Zero), SlackSchedule.NextOccurrence(new TimeOnly(14, 30), utc, Now));
        Assert.Equal(new DateTimeOffset(2026, 12, 16, 9, 57, 0, TimeSpan.Zero), SlackSchedule.NextOccurrence(new TimeOnly(9, 57), utc, Now));
        Assert.Equal(new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero), SlackSchedule.NextOccurrence(new TimeOnly(9, 0), utc, Now));
        var plusFive = TimeZoneInfo.CreateCustomTimeZone("Test+5", TimeSpan.FromHours(5), "Test+5", "Test+5");
        Assert.Equal(new DateTimeOffset(2026, 12, 16, 11, 0, 0, TimeSpan.Zero), SlackSchedule.NextOccurrence(new TimeOnly(16, 0), plusFive, Now));
        Assert.Same(TimeZoneInfo.Utc, SlackSchedule.Zone("Not/AZone"));
        Assert.Same(TimeZoneInfo.Utc, SlackSchedule.Zone(null));
        Assert.True(SlackSchedule.IsKnownZone("UTC"));
        Assert.False(SlackSchedule.IsKnownZone("Not/AZone"));
    }

    [Theory]
    [InlineData("https://hooks.slack.com/commands/T1/1/abc", true)]
    [InlineData("https://HOOKS.slack.com/commands/T1/1/abc", true)]
    [InlineData("http://hooks.slack.com/commands/T1/1/abc", false)]
    [InlineData("https://hooks.slack.com:8443/commands", false)]
    [InlineData("https://u:p@hooks.slack.com/commands", false)]
    [InlineData("https://evil.test/commands", false)]
    public void Response_urls_must_be_on_slack(string url, bool allowed) =>
        Assert.Equal(allowed, new SlackHosts(null).Allows(new Uri(url)));

    [Fact]
    public async Task Poster_sends_ephemeral_json_and_refuses_other_hosts()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK);
        var poster = new HttpSlackPoster(new HttpClient(handler), new SlackHosts("hooks.slack.com"));
        await poster.PostAsync(new Uri("https://hooks.slack.com/commands/x"), "Ava joined the call.", default);
        Assert.Contains("\"response_type\":\"ephemeral\"", handler.Body, StringComparison.Ordinal);
        Assert.Contains("Ava joined the call.", handler.Body, StringComparison.Ordinal);
        await Assert.ThrowsAsync<HttpRequestException>(() => poster.PostAsync(new Uri("https://evil.test/x"), "x", default));
        var failing = new HttpSlackPoster(new HttpClient(new RecordingHandler(HttpStatusCode.NotFound)), new SlackHosts(null));
        await Assert.ThrowsAsync<HttpRequestException>(() => failing.PostAsync(new Uri("https://hooks.slack.com/x"), "x", default));
    }

    [Theory]
    [InlineData(MeetingBotState.Scheduled, null, "Ava is scheduled for your meeting.")]
    [InlineData(MeetingBotState.Joining, null, "Ava is joining the meeting...")]
    [InlineData(MeetingBotState.Waiting_room, null, "Ava is in the waiting room. Please admit \"Ava\".")]
    [InlineData(MeetingBotState.In_call, null, "Ava joined the call.")]
    [InlineData(MeetingBotState.Left, "waiting_room_timeout", "Ava left the meeting (waiting room timeout).")]
    [InlineData(MeetingBotState.Failed, null, "Ava could not join the meeting.")]
    public void Status_lines_are_short_and_never_hold_the_url(MeetingBotState state, string? detail, string expected) =>
        Assert.Equal(expected, BotStatusRelay.StatusText("Ava", state, detail));

    internal sealed class RecordingHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public string Body { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status);
        }
    }
}
