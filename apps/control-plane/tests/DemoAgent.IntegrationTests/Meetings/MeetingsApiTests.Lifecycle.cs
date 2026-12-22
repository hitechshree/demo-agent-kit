extern alias meetings;

using System.Diagnostics.Metrics;
using System.Net;
using System.Text.Json.Nodes;
using DemoAgent.IntegrationTests.Api;
using DemoAgent.IntegrationTests.Database;
using DemoAgent.IntegrationTests.PostProcessing;
using DemoAgent.Shared.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Npgsql;
using meetings::DemoAgent.Meetings;
using meetings::DemoAgent.Meetings.Notifications;

namespace DemoAgent.IntegrationTests.Meetings;

/// <summary>
/// Task 2.7: meeting lifecycle scenarios end to end on the fake transport. Signed provider webhooks move the bot; the
/// <c>MeetingBotStateChanged</c> message Meetings publishes is handed to the real PostProcessing pipeline on the same
/// database, so a lobby timeout or a removal by the host still produces a stored brief (phase 2 exit criterion).
/// </summary>
public sealed partial class MeetingsApiTests
{
    [Fact]
    public async Task Host_removing_the_bot_from_the_lobby_still_produces_a_brief()
    {
        var url = UniqueUrl();
        var created = await CreateAsync(url);
        var botId = created.GetProperty("meeting_bot_id").GetGuid();
        var sessionId = created.GetProperty("session_id").GetGuid();
        var provider = "fake-" + botId.ToString("N");

        await ApiAssert.Ok(await PostHookAsync(NewEventId(), Event("bot.in_waiting_room", provider)));
        await ApiAssert.Ok(await PostHookAsync(NewEventId(), Event("bot.call_ended", provider, "bot_kicked_from_waiting_room")));

        Assert.Equal(("left", "bot_kicked_from_waiting_room"),
            (await f.BotColumnAsync(botId, "status"), await f.BotColumnAsync(botId, "leave_reason")));
        Assert.Null(await f.BotColumnAsync(botId, "admitted_at"));
        Assert.Equal("failed|meeting_ended", await SessionStatusAsync(sessionId));
        Assert.DoesNotContain(f.Notifier.Notices, n => n.MeetingBotId == botId); // a removal is not a timeout

        var body = await BriefFromLastStateAsync(botId, sessionId, "bot_kicked_from_waiting_room");
        Assert.Equal(("removed_by_host", "zoom", false),
            (Outcome(body), body["meeting"]!["platform"]!.GetValue<string>(), body["meeting"]!["admitted"]!.GetValue<bool>()));
        AssertNotLogged(url);
    }

    [Fact]
    public async Task Waiting_room_timeout_still_produces_a_brief()
    {
        using var timeouts = new MetricCollector<long>(Meters, MeetingsMetrics.MeterName, "meeting_waiting_room_timeouts_total");
        var created = await CreateAsync(UniqueUrl());
        var botId = created.GetProperty("meeting_bot_id").GetGuid();
        var sessionId = created.GetProperty("session_id").GetGuid();
        await ApiAssert.Ok(await PostHookAsync(NewEventId(), Event("bot.in_waiting_room", "fake-" + botId.ToString("N"))));

        f.Clock.Advance(TimeSpan.FromMinutes(10));
        await f.SweepAsync();

        Assert.Equal(MeetingBotService.ReasonWaitingRoomTimeout, await f.BotColumnAsync(botId, "leave_reason"));
        Assert.Contains(f.Notifier.Notices, n => n.MeetingBotId == botId && n.Kind == MeetingNotice.WaitingRoomTimeout);
        Assert.Contains(timeouts.GetMeasurementSnapshot(), m => Equals(m.Tags["platform"], "zoom"));
        var body = await BriefFromLastStateAsync(botId, sessionId, MeetingBotService.ReasonWaitingRoomTimeout);
        Assert.Equal("waiting_room_timeout", Outcome(body));
        Assert.StartsWith("The agent waited in the Zoom meeting's waiting room", body["summary"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Admitted_then_removed_by_the_host_records_admission_and_still_produces_a_brief()
    {
        using var admit = new MetricCollector<double>(Meters, MeetingsMetrics.MeterName, "meeting_time_to_admit_ms");
        var created = await CreateAsync(UniqueUrl());
        var botId = created.GetProperty("meeting_bot_id").GetGuid();
        var sessionId = created.GetProperty("session_id").GetGuid();
        var provider = "fake-" + botId.ToString("N");

        await ApiAssert.Ok(await PostHookAsync(NewEventId(), Event("bot.in_waiting_room", provider)));
        f.Clock.Advance(TimeSpan.FromSeconds(42));
        await ApiAssert.Ok(await PostHookAsync(NewEventId(), Event("bot.in_call_recording", provider)));
        Assert.NotNull(await f.BotColumnAsync(botId, "admitted_at"));
        Assert.Contains(admit.GetMeasurementSnapshot(), m => m.Value >= 42_000 && Equals(m.Tags["lobby"], "true"));

        await ApiAssert.Ok(await PostHookAsync(NewEventId(), Event("bot.call_ended", provider, "bot_kicked_from_call")));
        var body = await BriefFromLastStateAsync(botId, sessionId, "bot_kicked_from_call");
        Assert.Equal("removed_by_host", Outcome(body));
        Assert.True(body["meeting"]!["admitted"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Provider_reconnect_after_a_network_drop_does_not_move_an_admitted_bot()
    {
        var created = await CreateAsync(UniqueUrl());
        var botId = created.GetProperty("meeting_bot_id").GetGuid();
        var provider = "fake-" + botId.ToString("N");
        await ApiAssert.Ok(await PostHookAsync(NewEventId(), Event("bot.in_call_recording", provider)));
        var admittedAt = await f.BotColumnAsync(botId, "admitted_at");
        var published = f.Events.States.Count(s => s.MeetingBotId == botId);

        // The bot's connection drops and it rejoins: the provider reports joining and in call again.
        await ApiAssert.Ok(await PostHookAsync(NewEventId(), Event("bot.joining_call", provider)));
        await ApiAssert.Ok(await PostHookAsync(NewEventId(), Event("bot.in_call_not_recording", provider)));

        Assert.Equal("in_call", await f.BotColumnAsync(botId, "status"));
        Assert.Equal(admittedAt, await f.BotColumnAsync(botId, "admitted_at"));
        Assert.Equal(published, f.Events.States.Count(s => s.MeetingBotId == botId));
        await ApiAssert.Ok(await f.Client("editor").PostAsync($"/v1/meetings/bots/{botId}/pause", null), HttpStatusCode.Accepted);
        Assert.Contains(f.Events.Commands, c => c.SessionId == created.GetProperty("session_id").GetGuid()
            && c.Command == MeetingCommandCommand.Pause);
    }

    private IMeterFactory Meters => f.Factory.Services.GetRequiredService<IMeterFactory>();

    private static string NewEventId() => "msg_" + Guid.NewGuid().ToString("N");

    private static string Outcome(JsonNode body) => body["meeting"]!["outcome"]!.GetValue<string>();

    private Task<string?> SessionStatusAsync(Guid sessionId) =>
        f.Db.ScalarAsync<string>($"SELECT status || '|' || end_reason FROM core.sessions WHERE id = '{sessionId}'");

    /// <summary>Hands the bot's last published state change to PostProcessing and returns the stored brief.</summary>
    private async Task<JsonNode> BriefFromLastStateAsync(Guid botId, Guid sessionId, string detail)
    {
        var message = f.Events.States.Last(s => s.MeetingBotId == botId);
        Assert.Equal((MeetingBotState.Left, detail, f.TenantA, sessionId), (message.To, message.Detail, message.TenantId, message.SessionId));

        await using var app = NpgsqlDataSource.Create(f.Db.ConnectionFor(Roles.App));
        var rig = new MeetingBriefRig(app);
        try
        {
            await rig.MeetingEnded().HandleAsync(message, default);
            await rig.MeetingEnded().HandleAsync(message, default); // redelivery: still one brief
        }
        finally
        {
            // The pipeline meters usage (usage_monthly); other tests in this class assume TenantA starts with none.
            await using var ops = f.Db.CreateDb(Roles.Ops, tenant: null);
            await ops.UsageMonthly.Where(u => u.TenantId == f.TenantA).ExecuteDeleteAsync();
        }

        Assert.Equal(1, await f.Db.ScalarAsync<long>($"SELECT count(*) FROM core.briefs WHERE session_id = '{sessionId}'"));
        Assert.Empty(rig.Llm.Calls); // nobody spoke: a facts-only brief, no model call
        var json = (await f.Db.ScalarAsync<string>($"SELECT body::text FROM core.briefs WHERE session_id = '{sessionId}'"))!;
        Assert.DoesNotContain(Passcode, json, StringComparison.Ordinal);
        Assert.DoesNotContain("zoom.us", json, StringComparison.Ordinal);
        return JsonNode.Parse(json)!;
    }
}
