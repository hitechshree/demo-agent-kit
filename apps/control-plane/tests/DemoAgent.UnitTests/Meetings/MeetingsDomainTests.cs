extern alias meetings;

using System.Text.Json;
using DemoAgent.Shared.Contracts;
using meetings::DemoAgent.Meetings;
using meetings::DemoAgent.Meetings.Api;
using meetings::DemoAgent.Meetings.Domain;
using meetings::DemoAgent.Meetings.Webhooks;

namespace DemoAgent.UnitTests.Meetings;

public sealed class MeetingsDomainTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("https://zoom.us/j/123?pwd=abc", "zoom")]
    [InlineData("https://us02web.zoom.us/j/123", "zoom")]
    [InlineData("https://ZOOM.US./j/1", "zoom")]
    [InlineData("https://teams.microsoft.com/l/meetup-join/x", "teams")]
    [InlineData("https://teams.live.com/meet/123", "teams")]
    [InlineData("https://meet.google.com/abc-defg-hij", "meet")]
    [InlineData("http://zoom.us/j/1", null)]
    [InlineData("https://evilzoom.us/j/1", null)]
    [InlineData("https://zoom.us.evil.test/j/1", null)]
    [InlineData("https://user:pw@zoom.us/j/1", null)]
    [InlineData("https://zoom.us:8443/j/1", null)]
    [InlineData("https://meet.google.com.evil.test/x", null)]
    [InlineData("zoom.us/j/1", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Platform_is_detected_from_the_host_only(string? url, string? expected) =>
        Assert.Equal(expected, MeetingPlatforms.Detect(url));

    [Fact]
    public void Overlong_urls_are_rejected() =>
        Assert.Null(MeetingPlatforms.Detect("https://zoom.us/j/" + new string('1', MeetingPlatforms.MaxUrlLength)));

    public static TheoryData<MeetingBotState, MeetingBotState, bool> Transitions()
    {
        var allowed = new HashSet<(MeetingBotState, MeetingBotState)>
        {
            (MeetingBotState.Scheduled, MeetingBotState.Joining), (MeetingBotState.Scheduled, MeetingBotState.Left),
            (MeetingBotState.Scheduled, MeetingBotState.Failed), (MeetingBotState.Joining, MeetingBotState.Waiting_room),
            (MeetingBotState.Joining, MeetingBotState.In_call), (MeetingBotState.Joining, MeetingBotState.Left),
            (MeetingBotState.Joining, MeetingBotState.Failed), (MeetingBotState.Waiting_room, MeetingBotState.In_call),
            (MeetingBotState.Waiting_room, MeetingBotState.Left), (MeetingBotState.Waiting_room, MeetingBotState.Failed),
            (MeetingBotState.In_call, MeetingBotState.Left), (MeetingBotState.In_call, MeetingBotState.Failed),
        };
        var data = new TheoryData<MeetingBotState, MeetingBotState, bool>();
        foreach (var from in Enum.GetValues<MeetingBotState>())
        {
            foreach (var to in Enum.GetValues<MeetingBotState>())
            {
                data.Add(from, to, allowed.Contains((from, to)));
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Transitions))]
    public void State_machine_allows_exactly_the_documented_transitions(MeetingBotState from, MeetingBotState to, bool allowed) =>
        Assert.Equal(allowed, MeetingBotStateMachine.CanMove(from, to));

    [Fact]
    public void Wire_names_round_trip_and_unknown_names_fail()
    {
        foreach (var state in Enum.GetValues<MeetingBotState>())
        {
            Assert.Equal(state, MeetingBotStates.FromWire(MeetingBotStates.ToWire(state)));
        }

        Assert.Equal("waiting_room", MeetingBotStates.ToWire(MeetingBotState.Waiting_room));
        Assert.Throws<FormatException>(() => MeetingBotStates.FromWire("lobby"));
        Assert.True(MeetingBotStateMachine.IsFinal(MeetingBotState.Left));
        Assert.False(MeetingBotStateMachine.IsFinal(MeetingBotState.In_call));
    }

    [Theory]
    [InlineData("bot.joining_call", MeetingBotState.Joining)]
    [InlineData("bot.in_waiting_room", MeetingBotState.Waiting_room)]
    [InlineData("bot.in_call_recording", MeetingBotState.In_call)]
    [InlineData("bot.in_call_not_recording", MeetingBotState.In_call)]
    [InlineData("bot.call_ended", MeetingBotState.Left)]
    [InlineData("bot.done", MeetingBotState.Left)]
    [InlineData("bot.fatal", MeetingBotState.Failed)]
    public void Provider_events_map_to_states(string eventType, MeetingBotState expected) =>
        Assert.Equal(expected, ProviderEvent.Map(eventType));

    [Fact]
    public void Provider_event_parsing_keeps_only_safe_detail()
    {
        var evt = ProviderEvent.Parse("""
            {"event":"bot.call_ended","data":{"bot":{"id":"b-1","metadata":{}},"data":{"code":"call_ended","sub_code":"bot_kicked_from_call"}}}
            """u8);
        Assert.Equal(new ProviderEvent("bot.call_ended", "b-1", MeetingBotState.Left, "bot_kicked_from_call"), evt);

        var unsafeDetail = ProviderEvent.Parse("""
            {"event":"bot.fatal","data":{"bot":{"id":"b-1"},"data":{"sub_code":"https://zoom.us/j/1?pwd=x"}}}
            """u8);
        Assert.Null(unsafeDetail!.Detail);

        var unknown = ProviderEvent.Parse("""{"event":"transcript.data","data":{"bot":{"id":"b-1"}}}"""u8);
        Assert.Null(unknown!.State);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"event":1,"data":{"bot":{"id":"b"}}}""")]
    [InlineData("""{"event":"bot.done"}""")]
    [InlineData("""{"event":"bot.done","data":{"bot":{}}}""")]
    [InlineData("""{"event":"bot.done","data":{"bot":{"id":""}}}""")]
    public void Malformed_provider_events_are_null(string body) =>
        Assert.Null(ProviderEvent.Parse(System.Text.Encoding.UTF8.GetBytes(body)));

    [Fact]
    public void Valid_create_request_returns_the_platform() =>
        Assert.Equal("meet", CreateBotRules.Validate(Request("https://meet.google.com/abc-defg-hij"), Now));

    [Fact]
    public void Invalid_create_request_lists_every_field()
    {
        var bad = new CreateBotRequest("https://example.test/x", null, Guid.Empty, Now.AddDays(31),
            JsonDocument.Parse("[1]").RootElement, false);
        var error = Assert.Throws<MeetingsException>(() => CreateBotRules.Validate(bad, Now));
        Assert.Equal(400, error.Status);
        Assert.Equal(["app_id", "buyer_context", "join_at", "meeting_url", "persona_id"], error.Errors!.Keys.Order());
    }

    [Fact]
    public void Join_at_in_the_past_and_oversized_context_are_rejected()
    {
        var past = Request("https://zoom.us/j/1") with { JoinAt = Now.AddMinutes(-10) };
        Assert.Contains("join_at", Assert.Throws<MeetingsException>(() => CreateBotRules.Validate(past, Now)).Errors!.Keys);
        var big = Request("https://zoom.us/j/1") with
        {
            BuyerContext = JsonDocument.Parse(JsonSerializer.Serialize(new { notes = new string('x', 5000) })).RootElement,
        };
        Assert.Contains("buyer_context", Assert.Throws<MeetingsException>(() => CreateBotRules.Validate(big, Now)).Errors!.Keys);
    }

    [Fact]
    public void Request_text_never_contains_the_meeting_url()
    {
        var request = Request("https://zoom.us/j/123?pwd=secret");
        Assert.DoesNotContain("secret", request.ToString(), StringComparison.Ordinal);
        var join = new meetings::DemoAgent.Meetings.Transport.BotJoinRequest(Guid.Empty, "https://zoom.us/j/1?pwd=secret", "Ava",
            new Uri("https://demo.test/stage/"), false);
        Assert.DoesNotContain("secret", join.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Settings_are_required_and_checked()
    {
        var ok = new MeetingsOptions { AppConnection = "Host=x", OpsConnection = "Host=y" };
        MeetingsSetup.RequireSettings(ok, developmentLike: true);
        var prod = Assert.Throws<InvalidOperationException>(() => MeetingsSetup.RequireSettings(ok, developmentLike: false));
        Assert.Contains("REDIS_URL", prod.Message, StringComparison.Ordinal);
        Assert.Contains("RABBITMQ_URL", prod.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => MeetingsSetup.RequireSettings(new MeetingsOptions(), developmentLike: true));
        Assert.Throws<InvalidOperationException>(() => MeetingsSetup.RequireSettings(
            new MeetingsOptions { AppConnection = "a", OpsConnection = "b", WaitingRoomTimeoutMinutes = 0 }, true));
        Assert.Throws<InvalidOperationException>(() => MeetingsSetup.RequireSettings(
            new MeetingsOptions { AppConnection = "a", OpsConnection = "b", PublicBaseUrl = "ftp://x" }, true));
        Assert.True(ok.UsesFakeTransport);
        Assert.Equal(TimeSpan.FromMinutes(10), ok.WaitingRoomTimeout);
    }

    [Fact]
    public void Data_sources_refuse_settings_that_could_leak_the_tenant()
    {
        Assert.Throws<InvalidOperationException>(() => MeetingsSetup.CreateDataSource("Host=x;No Reset On Close=true"));
        Assert.Throws<InvalidOperationException>(() => MeetingsSetup.CreateDataSource("Host=x;Multiplexing=true"));
    }

    private static CreateBotRequest Request(string url) =>
        new(url, Guid.CreateVersion7(), null, null, JsonDocument.Parse("""{"company":"Acme"}""").RootElement, false);
}
