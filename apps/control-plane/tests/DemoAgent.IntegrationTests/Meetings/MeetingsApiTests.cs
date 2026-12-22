extern alias meetings;

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using DemoAgent.Core.Api.Seed;
using DemoAgent.IntegrationTests.Api;
using DemoAgent.Shared.Contracts;
using Microsoft.EntityFrameworkCore;
using meetings::DemoAgent.Meetings;
using meetings::DemoAgent.Meetings.Notifications;
using meetings::DemoAgent.Meetings.Transport;
using meetings::DemoAgent.Meetings.Webhooks;

namespace DemoAgent.IntegrationTests.Meetings;

/// <summary>Task 2.1 end to end with the fake transport: API, every transition, scheduling, webhook, encryption.</summary>
[Trait("Category", "Integration")]
[Collection(Database.PostgresTestGroup.Name)]
public sealed partial class MeetingsApiTests(MeetingsFixture f) : IClassFixture<MeetingsFixture>
{
    private const string Passcode = "Pz9Secret";

    private static string UniqueUrl() =>
        $"https://us02web.zoom.us/j/{Random.Shared.NextInt64(10_000_000_000, 99_999_999_999)}?pwd={Passcode}";

    [Fact]
    public async Task Immediate_bot_joins_through_the_transport_and_the_url_is_encrypted_at_rest()
    {
        var url = UniqueUrl();
        var created = await CreateAsync(url);
        Assert.Equal("joining", created.GetProperty("status").GetString());
        var botId = created.GetProperty("meeting_bot_id").GetGuid();
        var sessionId = created.GetProperty("session_id").GetGuid();

        var join = Assert.Single(f.Transport.Joins, j => j.MeetingBotId == botId);
        Assert.Equal(url, join.MeetingUrl);
        Assert.Equal("Ava", join.BotName);
        Assert.Equal($"https://demo.test/stage/?meeting_bot_id={botId}", join.StageUrl.AbsoluteUri);

        // Encryption at rest: neither the URL nor its passcode nor its host appears in the stored bytes.
        var stored = await f.Db.ScalarAsync<byte[]>($"SELECT meeting_url_enc FROM meetings.meeting_bots WHERE id = '{botId}'");
        Assert.NotNull(stored);
        var asText = Encoding.Latin1.GetString(stored!);
        Assert.DoesNotContain(Passcode, asText, StringComparison.Ordinal);
        Assert.DoesNotContain("zoom.us", asText, StringComparison.Ordinal);
        Assert.False(await f.Db.ScalarAsync<bool>(
            $"SELECT position(convert_to('{Passcode}', 'UTF8') in meeting_url_enc) > 0 FROM meetings.meeting_bots WHERE id = '{botId}'"));

        Assert.Equal("fake-" + botId.ToString("N"), await f.BotColumnAsync(botId, "provider_bot_id"));
        Assert.Equal("zoom", await f.BotColumnAsync(botId, "platform"));
        Assert.Equal("meeting|requested", await f.Db.ScalarAsync<string>(
            $"SELECT channel || '|' || status FROM core.sessions WHERE id = '{sessionId}'"));
        Assert.Equal(DevSeeder.AdminUserId.ToString(), await f.BotColumnAsync(botId, "requested_by"));

        var view = await ApiAssert.Ok(await f.Client("viewer").GetAsync($"/v1/meetings/bots/{botId}"));
        Assert.Equal("joining", view.GetProperty("status").GetString());
        Assert.False(view.TryGetProperty("meeting_url", out _));
        Assert.DoesNotContain(Passcode, view.GetRawText(), StringComparison.Ordinal);
        AssertNotLogged(url);
    }

    [Fact]
    public async Task Every_transition_with_the_fake_lobby_admit_and_leave()
    {
        var botId = (await CreateAsync(UniqueUrl())).GetProperty("meeting_bot_id").GetGuid();

        Assert.True(await Apply(botId, MeetingBotState.Waiting_room));
        var check = Assert.Single(f.Scheduler.Jobs, j => j.BotId == botId && j.Kind == "waiting-room");
        Assert.Equal(f.Clock.GetUtcNow() + TimeSpan.FromMinutes(10), check.At);
        Assert.True(await Apply(botId, MeetingBotState.In_call));
        Assert.NotNull(await f.BotColumnAsync(botId, "admitted_at"));
        Assert.False(await Apply(botId, MeetingBotState.In_call)); // repeated: no-op
        Assert.True(await Apply(botId, MeetingBotState.Left, "bot_kicked_from_call"));

        Assert.Equal("left", await f.BotColumnAsync(botId, "status"));
        Assert.Equal("bot_kicked_from_call", await f.BotColumnAsync(botId, "leave_reason"));
        Assert.NotNull(await f.BotColumnAsync(botId, "left_at"));
        var states = f.Events.States.Where(s => s.MeetingBotId == botId).Select(s => (s.From, s.To)).ToList();
        Assert.Equal(
            [(MeetingBotState.Scheduled, MeetingBotState.Joining), (MeetingBotState.Joining, MeetingBotState.Waiting_room),
             (MeetingBotState.Waiting_room, MeetingBotState.In_call), (MeetingBotState.In_call, MeetingBotState.Left)],
            states);
    }

    [Fact]
    public async Task Direct_admit_and_failure_paths_and_invalid_transitions_are_ignored()
    {
        var admitted = (await CreateAsync(UniqueUrl())).GetProperty("meeting_bot_id").GetGuid();
        Assert.True(await Apply(admitted, MeetingBotState.In_call));
        Assert.False(await Apply(admitted, MeetingBotState.Joining));
        Assert.False(await Apply(admitted, MeetingBotState.Waiting_room));
        Assert.True(await Apply(admitted, MeetingBotState.Failed));
        Assert.Equal("provider_fatal", await f.BotColumnAsync(admitted, "leave_reason"));
        Assert.False(await Apply(admitted, MeetingBotState.In_call));
        Assert.False(await Apply(admitted, MeetingBotState.Left));
        Assert.Equal("failed", await f.BotColumnAsync(admitted, "status"));

        var lobby = (await CreateAsync(UniqueUrl())).GetProperty("meeting_bot_id").GetGuid();
        Assert.True(await Apply(lobby, MeetingBotState.Waiting_room));
        Assert.True(await Apply(lobby, MeetingBotState.Failed));

        var joining = await CreateAsync(UniqueUrl());
        var joiningId = joining.GetProperty("meeting_bot_id").GetGuid();
        Assert.True(await Apply(joiningId, MeetingBotState.Left));
        // A bot that ends before any worker took the session closes the session.
        Assert.Equal("failed|meeting_ended", await f.Db.ScalarAsync<string>(
            $"SELECT status || '|' || end_reason FROM core.sessions WHERE id = '{joining.GetProperty("session_id").GetGuid()}'"));

        var scheduled = (await CreateAsync(UniqueUrl(), joinAt: f.Clock.GetUtcNow().AddHours(1))).GetProperty("meeting_bot_id").GetGuid();
        Assert.False(await Apply(scheduled, MeetingBotState.In_call));
        Assert.False(await Apply(scheduled, MeetingBotState.Waiting_room));
        Assert.True(await Apply(scheduled, MeetingBotState.Failed));
        Assert.Contains(f.Logs.Lines, l => l.Contains("invalid transition", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Provider_error_fails_the_bot_and_its_session()
    {
        f.Transport.FailJoinsWith = new MeetingTransportException("Recall create bot failed with HTTP 507.");
        try
        {
            var created = await CreateAsync(UniqueUrl());
            Assert.Equal("failed", created.GetProperty("status").GetString());
            var botId = created.GetProperty("meeting_bot_id").GetGuid();
            Assert.Equal(MeetingBotService.ReasonProviderError, await f.BotColumnAsync(botId, "leave_reason"));
            Assert.Equal("failed|worker_error", await f.Db.ScalarAsync<string>(
                $"SELECT status || '|' || end_reason FROM core.sessions WHERE id = '{created.GetProperty("session_id").GetGuid()}'"));
        }
        finally
        {
            f.Transport.FailJoinsWith = null;
        }
    }

    [Fact]
    public async Task Scheduled_bot_joins_60_seconds_before_join_at_once()
    {
        var joinAt = f.Clock.GetUtcNow().AddMinutes(30);
        var created = await CreateAsync(UniqueUrl(), joinAt);
        Assert.Equal("scheduled", created.GetProperty("status").GetString());
        var botId = created.GetProperty("meeting_bot_id").GetGuid();
        var job = Assert.Single(f.Scheduler.Jobs, j => j.BotId == botId);
        Assert.Equal(("join", f.TenantA, joinAt.AddSeconds(-60)), (job.Kind, job.TenantId, job.At));
        Assert.DoesNotContain(f.Transport.Joins, j => j.MeetingBotId == botId);

        await f.SweepAsync();
        Assert.Equal("scheduled", await f.BotColumnAsync(botId, "status")); // not due yet

        f.Clock.Advance(TimeSpan.FromMinutes(29));
        await f.SweepAsync();
        Assert.Equal("joining", await f.BotColumnAsync(botId, "status"));
        Assert.Equal(MeetingBotState.Joining, await f.AsTenantAsync(s => s.JoinAsync(botId, default))); // the job fires too
        Assert.Single(f.Transport.Joins, j => j.MeetingBotId == botId);
    }

    [Fact]
    public async Task Waiting_room_timeout_leaves_and_notifies_the_requester()
    {
        var created = await CreateAsync(UniqueUrl());
        var botId = created.GetProperty("meeting_bot_id").GetGuid();
        Assert.True(await Apply(botId, MeetingBotState.Waiting_room));

        Assert.False(await f.AsTenantAsync(s => s.CheckWaitingRoomAsync(botId, default))); // too early
        f.Clock.Advance(TimeSpan.FromMinutes(10));
        await f.SweepAsync();

        Assert.Equal("left", await f.BotColumnAsync(botId, "status"));
        Assert.Equal(MeetingBotService.ReasonWaitingRoomTimeout, await f.BotColumnAsync(botId, "leave_reason"));
        Assert.Contains("fake-" + botId.ToString("N"), f.Transport.Leaves);
        var notice = Assert.Single(f.Notifier.Notices, n => n.MeetingBotId == botId);
        Assert.Equal(new MeetingNotice(MeetingNotice.WaitingRoomTimeout, f.TenantA, botId,
            created.GetProperty("session_id").GetGuid(), DevSeeder.AdminUserId, "zoom"), notice);
        Assert.False(await f.AsTenantAsync(s => s.CheckWaitingRoomAsync(botId, default))); // once
    }

    [Fact]
    public async Task Leave_pause_and_resume_send_commands_to_the_worker()
    {
        var created = await CreateAsync(UniqueUrl());
        var botId = created.GetProperty("meeting_bot_id").GetGuid();
        var sessionId = created.GetProperty("session_id").GetGuid();
        var client = f.Client("editor");

        await ApiAssert.Problem(await client.PostAsync($"/v1/meetings/bots/{botId}/pause", null), HttpStatusCode.Conflict, "conflict");
        Assert.True(await Apply(botId, MeetingBotState.In_call));
        await ApiAssert.Ok(await client.PostAsync($"/v1/meetings/bots/{botId}/pause", null), HttpStatusCode.Accepted);
        await ApiAssert.Ok(await client.PostAsync($"/v1/meetings/bots/{botId}/resume", null), HttpStatusCode.Accepted);
        var left = await ApiAssert.Ok(await client.PostAsync($"/v1/meetings/bots/{botId}/leave", null));
        Assert.Equal("left", left.GetProperty("status").GetString());
        Assert.Equal(MeetingBotService.ReasonApiLeave, left.GetProperty("leave_reason").GetString());
        Assert.Equal(
            [MeetingCommandCommand.Pause, MeetingCommandCommand.Resume, MeetingCommandCommand.Leave],
            f.Events.Commands.Where(c => c.SessionId == sessionId).Select(c => c.Command));
        Assert.Contains("fake-" + botId.ToString("N"), f.Transport.Leaves);
        // Leaving again is idempotent.
        await ApiAssert.Ok(await client.PostAsync($"/v1/meetings/bots/{botId}/leave", null));

        var scheduled = (await CreateAsync(UniqueUrl(), f.Clock.GetUtcNow().AddHours(2))).GetProperty("meeting_bot_id").GetGuid();
        var cancelled = await ApiAssert.Ok(await client.PostAsync($"/v1/meetings/bots/{scheduled}/leave", null));
        Assert.Equal(MeetingBotService.ReasonCancelled, cancelled.GetProperty("leave_reason").GetString());
    }

    [Fact]
    public async Task Webhook_applies_signed_events_once()
    {
        var botId = (await CreateAsync(UniqueUrl())).GetProperty("meeting_bot_id").GetGuid();
        var body = Event("bot.in_waiting_room", "fake-" + botId.ToString("N"));
        var eventId = "msg_" + Guid.NewGuid().ToString("N");

        var first = await ApiAssert.Ok(await PostHookAsync(eventId, body));
        Assert.Equal("applied", first.GetProperty("status").GetString());
        Assert.Equal("waiting_room", await f.BotColumnAsync(botId, "status"));

        // Replay of the same event id (even after the bot moved on) changes nothing.
        Assert.True(await Apply(botId, MeetingBotState.In_call));
        var replay = await ApiAssert.Ok(await PostHookAsync(eventId, body));
        Assert.Equal("duplicate", replay.GetProperty("status").GetString());
        Assert.Equal("in_call", await f.BotColumnAsync(botId, "status"));

        var ended = await ApiAssert.Ok(await PostHookAsync("msg_" + Guid.NewGuid().ToString("N"),
            Event("bot.call_ended", "fake-" + botId.ToString("N"), "call_ended_by_host")));
        Assert.Equal("applied", ended.GetProperty("status").GetString());
        Assert.Equal("call_ended_by_host", await f.BotColumnAsync(botId, "leave_reason"));
    }

    [Fact]
    public async Task Webhook_rejects_bad_signatures_and_stale_timestamps_and_ignores_unknowns()
    {
        var body = Event("bot.done", "fake-unknown");
        await ApiAssert.Problem(await PostHookAsync("msg_x", body, signature: "v1,AAAA"), HttpStatusCode.Unauthorized, "unauthorized");
        await ApiAssert.Problem(await PostHookAsync("msg_y", body, at: f.Clock.GetUtcNow().AddMinutes(-6)),
            HttpStatusCode.Unauthorized, "unauthorized");
        await ApiAssert.Problem(await PostHookAsync("msg_z", body, omitHeaders: true), HttpStatusCode.Unauthorized, "unauthorized");

        Assert.Equal("unknown_bot", (await ApiAssert.Ok(await PostHookAsync("msg_" + Guid.NewGuid(), body)))
            .GetProperty("status").GetString());
        Assert.Equal("ignored", (await ApiAssert.Ok(await PostHookAsync("msg_" + Guid.NewGuid(), Event("bot.output_log", "fake-1"))))
            .GetProperty("status").GetString());
        await ApiAssert.Problem(await PostHookAsync("msg_" + Guid.NewGuid(), "[1,2]"), HttpStatusCode.BadRequest, "validation_failed");
    }

    [Fact]
    public async Task Validation_roles_and_tenant_isolation()
    {
        var client = f.Client();
        await ApiAssert.Invalid(await client.PostJson("/v1/meetings/bots", new { meeting_url = "https://evil.test/j/1", app_id = DevSeeder.FixtureAppId }), "meeting_url");
        await ApiAssert.Invalid(await client.PostJson("/v1/meetings/bots", new { meeting_url = UniqueUrl(), app_id = DevSeeder.FixtureAppId, recording = true }), "recording");
        await ApiAssert.NotFound(await client.PostJson("/v1/meetings/bots", new { meeting_url = UniqueUrl(), app_id = Guid.CreateVersion7() }));
        await ApiAssert.NotFound(await client.PostJson("/v1/meetings/bots", new { meeting_url = UniqueUrl(), app_id = DevSeeder.FixtureAppId, persona_id = Guid.CreateVersion7() }));
        await ApiAssert.Forbidden(await f.Client("viewer").PostJson("/v1/meetings/bots", new { meeting_url = UniqueUrl(), app_id = DevSeeder.FixtureAppId }));
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.Factory.CreateClient().GetAsync($"/v1/meetings/bots/{Guid.CreateVersion7()}")).StatusCode);

        var botId = (await CreateAsync(UniqueUrl())).GetProperty("meeting_bot_id").GetGuid();
        await ApiAssert.NotFound(await f.Client("owner", Guid.CreateVersion7()).GetAsync($"/v1/meetings/bots/{botId}"));
        await ApiAssert.NotFound(await client.GetAsync($"/v1/meetings/bots/{Guid.CreateVersion7()}"));
        Assert.Equal(HttpStatusCode.OK, (await f.Factory.CreateClient().GetAsync("/health/ready")).StatusCode);
    }

    [Fact]
    public async Task Hard_stop_with_the_allowance_used_up_refuses_new_meeting_bots()
    {
        // ADR 0027: the internal plan allows 1000 minutes; with the hard stop on and 1000 used, no new meeting session.
        var now = f.Clock.GetUtcNow().ToUniversalTime();
        var month = new DateOnly(now.Year, now.Month, 1);
        var sessions = await f.Db.ScalarAsync<long>("SELECT count(*) FROM core.sessions");
        await using (var ops = f.Db.CreateDb(Database.Roles.Ops, tenant: null))
        {
            ops.UsageMonthly.Add(new DemoAgent.Core.Api.Data.Entities.UsageMonthly { TenantId = f.TenantA, Month = month, Minutes = 1000m });
            await ops.SaveChangesAsync();
            await ops.Tenants.Where(t => t.Id == f.TenantA).ExecuteUpdateAsync(t => t.SetProperty(x => x.HardStopAtAllowance, true));
        }

        try
        {
            var response = await f.Client().PostJson("/v1/meetings/bots", new { meeting_url = UniqueUrl(), app_id = DevSeeder.FixtureAppId });
            var problem = await ApiAssert.Problem(response, HttpStatusCode.PaymentRequired, "quota_exceeded");
            Assert.Equal("Tenant has used 1000 of 1000 minutes this month.", problem.GetProperty("detail").GetString());
            Assert.Equal(sessions, await f.Db.ScalarAsync<long>("SELECT count(*) FROM core.sessions"));

            await using (var ops = f.Db.CreateDb(Database.Roles.Ops, tenant: null))
            {
                await ops.Tenants.Where(t => t.Id == f.TenantA).ExecuteUpdateAsync(t => t.SetProperty(x => x.HardStopAtAllowance, false));
            }

            Assert.Equal("joining", (await CreateAsync(UniqueUrl())).GetProperty("status").GetString());
        }
        finally
        {
            await using var ops = f.Db.CreateDb(Database.Roles.Ops, tenant: null);
            await ops.UsageMonthly.Where(u => u.TenantId == f.TenantA).ExecuteDeleteAsync();
            await ops.Tenants.Where(t => t.Id == f.TenantA).ExecuteUpdateAsync(t => t.SetProperty(x => x.HardStopAtAllowance, false));
        }
    }

    [Fact]
    public async Task Meeting_urls_are_deleted_24_hours_after_the_bot_left()
    {
        var botId = (await CreateAsync(UniqueUrl())).GetProperty("meeting_bot_id").GetGuid();
        Assert.True(await Apply(botId, MeetingBotState.Left));
        await f.SweepAsync();
        Assert.NotNull(await f.BotColumnAsync(botId, "meeting_url_enc"));

        f.Clock.Advance(TimeSpan.FromHours(24));
        var result = await f.SweepAsync();
        Assert.True(result.UrlsPurged >= 1);
        Assert.Null(await f.BotColumnAsync(botId, "meeting_url_enc"));
        Assert.Equal("left", (await ApiAssert.Ok(await f.Client().GetAsync($"/v1/meetings/bots/{botId}"))).GetProperty("status").GetString());
    }

    private async Task<JsonElement> CreateAsync(string url, DateTimeOffset? joinAt = null)
    {
        var response = await f.Client().PostJson("/v1/meetings/bots", new
        {
            meeting_url = url, app_id = DevSeeder.FixtureAppId, join_at = joinAt,
            buyer_context = new { company = "Acme", notes = "reports" }, recording = false,
        });
        Assert.NotNull(response.Headers.Location);
        return await ApiAssert.Ok(response, HttpStatusCode.Created);
    }

    private Task<bool> Apply(Guid botId, MeetingBotState to, string? detail = null) =>
        f.AsTenantAsync(s => s.ApplyProviderStateAsync(botId, to, detail, default));

    private static string Event(string type, string providerBotId, string? subCode = null) =>
        JsonSerializer.Serialize(new { @event = type, data = new { bot = new { id = providerBotId }, data = new { sub_code = subCode } } });

    private async Task<HttpResponseMessage> PostHookAsync(string id, string body, string? signature = null,
        DateTimeOffset? at = null, bool omitHeaders = false)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var ts = (at ?? f.Clock.GetUtcNow()).ToUnixTimeSeconds();
        using var request = new HttpRequestMessage(HttpMethod.Post, WebhookEndpoint.Path) { Content = new ByteArrayContent(bytes) };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        if (!omitHeaders)
        {
            request.Headers.Add("webhook-id", id);
            request.Headers.Add("webhook-timestamp", ts.ToString(CultureInfo.InvariantCulture));
            request.Headers.Add("webhook-signature", signature ?? new WebhookSignature(MeetingsFixture.WebhookSecret).Sign(id, ts, bytes));
        }

        return await f.Factory.CreateClient().SendAsync(request);
    }

    private void AssertNotLogged(string url)
    {
        foreach (var line in f.Logs.Lines)
        {
            Assert.DoesNotContain(Passcode, line, StringComparison.Ordinal);
            Assert.DoesNotContain(url, line, StringComparison.Ordinal);
        }
    }
}
