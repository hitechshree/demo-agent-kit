using System.Text.Json;
using DemoAgent.Meetings.Api;
using DemoAgent.Meetings.Data;
using DemoAgent.Meetings.Domain;
using DemoAgent.Meetings.EntryPoints;
using DemoAgent.Meetings.Messaging;
using DemoAgent.Meetings.Notifications;
using DemoAgent.Meetings.Scheduling;
using DemoAgent.Meetings.Security;
using DemoAgent.Meetings.Transport;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Http;
using DemoAgent.Shared.Messaging;
using DemoAgent.Shared.Metering;
using DemoAgent.Shared.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DemoAgent.Meetings;

/// <summary>
/// Meeting bots for the current tenant (scoped; the tenant is set from the JWT, or by the webhook and the scheduler
/// from the bot row). Every state change is a conditional update from the state that was read, so concurrent webhooks,
/// jobs and API calls cannot move a bot twice; invalid transitions are logged and ignored (task 2.1).
/// </summary>
public sealed partial class MeetingBotService(
    MeetingsDb db, ITenantContext tenant, IMeetingTransport transport, MeetingUrlProtector urls, IMeetingEvents events,
    INotifier notifier, IMeetingScheduler scheduler, IOptions<MeetingsOptions> options, TimeProvider clock,
    BotStatusRelay relay, PlanAllowances plans, MeetingsMetrics metrics, ILogger<MeetingBotService> logger)
{
    public const string ReasonCancelled = "cancelled";
    public const string ReasonApiLeave = "api_leave";
    public const string ReasonProviderError = "provider_error";
    public const string ReasonWaitingRoomTimeout = "waiting_room_timeout";

    public const int MaxList = 200;

    private readonly CoreRecords _core = new(db);

    public Task<CreateBotResponse> CreateAsync(CreateBotRequest request, Guid? requestedBy, CancellationToken ct) =>
        CreateAsync(request, BotOrigin.Api(requestedBy), ct);

    public async Task<CreateBotResponse> CreateAsync(CreateBotRequest request, BotOrigin origin, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(origin);
        var requestedBy = origin.RequestedBy;
        var now = clock.GetUtcNow();
        var platform = CreateBotRules.Validate(request, now);
        var tenantId = TenantId;
        var appId = request.AppId!.Value;
        if (!await _core.AppExistsAsync(appId, ct).ConfigureAwait(false))
        {
            throw MeetingsException.NotFound("Target app");
        }

        var mapId = await _core.PublishedMapAsync(appId, ct).ConfigureAwait(false)
            ?? throw new MeetingsException(ErrorCodes.AppNotReady, 409, "App not ready", "The app has no published map.");
        var personaId = await _core.PersonaAsync(request.PersonaId, ct).ConfigureAwait(false)
            ?? throw (request.PersonaId is null
                ? new MeetingsException(ErrorCodes.AppNotReady, 409, "App not ready", "The tenant has no persona.")
                : MeetingsException.NotFound("Persona"));
        if (request.Recording && !await _core.MeetingRecordingEnabledAsync(tenantId, ct).ConfigureAwait(false))
        {
            throw MeetingsException.Validation("recording", "Meeting recording is turned off for this tenant.");
        }

        await EnsureMinutesLeftAsync(tenantId, now, ct).ConfigureAwait(false);
        var requester = requestedBy is { } user && await _core.UserExistsAsync(user, ct).ConfigureAwait(false) ? user : (Guid?)null;
        var botName = await _core.PersonaNameAsync(personaId, ct).ConfigureAwait(false);
        var language = await _core.PersonaLanguageAsync(personaId, ct).ConfigureAwait(false);
        var region = await _core.RegionAsync(tenantId, ct).ConfigureAwait(false);
        var sessionId = Guid.CreateVersion7();
        var joinNow = request.JoinAt is not { } joinAt || joinAt - IMeetingScheduler.JoinLead <= now;
        var bot = MeetingBot.Create(tenantId, sessionId, platform, urls.Protect(request.MeetingUrl!.Trim()),
            transport.ProviderName, botName[..Math.Min(botName.Length, 100)], request.JoinAt, requester, request.Recording,
            BuyerContext(request.BuyerContext), now, origin.Source, Truncate(origin.Title, 300));

        var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using (tx.ConfigureAwait(false))
        {
            await _core.InsertSessionAsync(sessionId, tenantId, appId, personaId, mapId, language, region, ct).ConfigureAwait(false);
            db.MeetingBots.Add(bot);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        LogCreated(bot.Id, platform, joinNow);
        var status = MeetingBotState.Scheduled;
        if (joinNow && origin.DeferJoin)
        {
            await scheduler.ScheduleJoinAsync(tenantId, bot.Id, now, ct).ConfigureAwait(false);
        }
        else if (joinNow)
        {
            status = await JoinAsync(bot.Id, ct).ConfigureAwait(false);
        }
        else
        {
            await scheduler.ScheduleJoinAsync(tenantId, bot.Id, request.JoinAt!.Value - IMeetingScheduler.JoinLead, ct)
                .ConfigureAwait(false);
        }

        return new CreateBotResponse(bot.Id, sessionId, MeetingBotStates.ToWire(status));
    }

    /// <summary>
    /// The hard stop (ADR 0027), as in Core.Api for widget and link sessions: with it on and this month's minutes used up,
    /// no new meeting session is created (402 <c>quota_exceeded</c>). Bots already scheduled keep their session.
    /// </summary>
    private async Task EnsureMinutesLeftAsync(Guid tenantId, DateTimeOffset now, CancellationToken ct)
    {
        var quota = await _core.QuotaAsync(tenantId, UsageMath.MonthOf(now), ct).ConfigureAwait(false);
        var allowance = plans.For(quota.Plan, quota.OwnAllowance);
        if (quota.HardStop && UsageMath.IsExhausted(quota.MinutesUsed, allowance))
        {
            throw new MeetingsException(ErrorCodes.QuotaExceeded, 402, "Monthly minutes allowance reached",
                $"Tenant has used {quota.MinutesUsed:0} of {allowance} minutes this month.");
        }
    }

    /// <summary>The tenant's bots, newest first (admin console Meetings page).</summary>
    public async Task<BotList> ListAsync(int limit, CancellationToken ct)
    {
        var bots = await db.MeetingBots.AsNoTracking().OrderByDescending(b => b.CreatedAt).ThenByDescending(b => b.Id)
            .Take(Math.Clamp(limit, 1, MaxList)).ToListAsync(ct).ConfigureAwait(false);
        return new BotList([.. bots.Select(BotView.From)]);
    }

    public async Task<BotView> GetAsync(Guid id, CancellationToken ct) => BotView.From(await LoadAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Sends a scheduled bot to its meeting: claims it (scheduled -> joining) so only one caller sends it, then asks the
    /// provider. A provider error fails the bot. Returns the bot's state afterwards.
    /// </summary>
    public async Task<MeetingBotState> JoinAsync(Guid id, CancellationToken ct)
    {
        var bot = await LoadAsync(id, ct).ConfigureAwait(false);
        if (bot.Status != MeetingBotState.Scheduled || bot.MeetingUrlEnc is null)
        {
            return bot.Status;
        }

        if (!await MoveAsync(bot, MeetingBotState.Joining, null, ct).ConfigureAwait(false))
        {
            return (await LoadAsync(id, ct).ConfigureAwait(false)).Status;
        }

        try
        {
            var request = new BotJoinRequest(bot.Id, urls.Unprotect(bot.MeetingUrlEnc), bot.BotName, StageUrl(bot.Id),
                bot.RecordingAllowed);
            var providerBotId = await transport.CreateBotAsync(request, ct).ConfigureAwait(false);
            await db.MeetingBots.Where(b => b.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(b => b.ProviderBotId, providerBotId), ct).ConfigureAwait(false);
            metrics.JoinAttempted(joined: true);
            return MeetingBotState.Joining;
        }
        catch (Exception ex) when (ex is MeetingTransportException or HttpRequestException or TaskCanceledException
                                   && !ct.IsCancellationRequested)
        {
            LogProviderError(id, ex.GetType().Name);
            metrics.JoinAttempted(joined: false);
            var joining = await LoadAsync(id, ct).ConfigureAwait(false);
            await MoveAsync(joining, MeetingBotState.Failed, ReasonProviderError, ct).ConfigureAwait(false);
            return MeetingBotState.Failed;
        }
    }

    /// <summary>A provider state for one of this tenant's bots (webhook or fake). Invalid or repeated ones are ignored.</summary>
    public async Task<bool> ApplyProviderStateAsync(Guid id, MeetingBotState to, string? detail, CancellationToken ct)
    {
        var bot = await LoadAsync(id, ct).ConfigureAwait(false);
        return await MoveAsync(bot, to, detail, ct).ConfigureAwait(false);
    }

    /// <summary>Leave now: a scheduled bot is cancelled; a joined bot is told to leave and removed from the call.</summary>
    public async Task<BotView> LeaveAsync(Guid id, CancellationToken ct)
    {
        var bot = await LoadAsync(id, ct).ConfigureAwait(false);
        if (MeetingBotStateMachine.IsFinal(bot.Status))
        {
            return BotView.From(bot);
        }

        if (bot.Status == MeetingBotState.In_call)
        {
            await events.SendCommandAsync(bot.SessionId, Command(MeetingCommandCommand.Leave), ct).ConfigureAwait(false);
        }

        if (bot.ProviderBotId is { } providerBotId)
        {
            await transport.LeaveAsync(providerBotId, ct).ConfigureAwait(false);
        }

        await MoveAsync(bot, MeetingBotState.Left, bot.Status == MeetingBotState.Scheduled ? ReasonCancelled : ReasonApiLeave, ct)
            .ConfigureAwait(false);
        return BotView.From(await LoadAsync(id, ct).ConfigureAwait(false));
    }

    /// <summary>Pause or resume the agent in the call (MeetingCommand to the worker; hard rule 10).</summary>
    public async Task<BotView> CommandAsync(Guid id, MeetingCommandCommand command, CancellationToken ct)
    {
        var bot = await LoadAsync(id, ct).ConfigureAwait(false);
        if (bot.Status != MeetingBotState.In_call)
        {
            throw MeetingsException.Conflict("The bot is not in the call.");
        }

        await events.SendCommandAsync(bot.SessionId, Command(command), ct).ConfigureAwait(false);
        return BotView.From(bot);
    }

    /// <summary>Waiting-room timeout: a bot still in the lobby after the timeout leaves and the requester is told.</summary>
    public async Task<bool> CheckWaitingRoomAsync(Guid id, CancellationToken ct)
    {
        var bot = await LoadAsync(id, ct).ConfigureAwait(false);
        if (bot.Status != MeetingBotState.Waiting_room
            || clock.GetUtcNow() - bot.StatusChangedAt < options.Value.WaitingRoomTimeout)
        {
            return false;
        }

        if (bot.ProviderBotId is { } providerBotId)
        {
            await transport.LeaveAsync(providerBotId, ct).ConfigureAwait(false);
        }

        if (!await MoveAsync(bot, MeetingBotState.Left, ReasonWaitingRoomTimeout, ct).ConfigureAwait(false))
        {
            return false;
        }

        metrics.WaitingRoomTimedOut(bot.Platform);
        await notifier.NotifyAsync(new MeetingNotice(MeetingNotice.WaitingRoomTimeout, bot.TenantId, bot.Id, bot.SessionId,
            bot.RequestedBy, bot.Platform), ct).ConfigureAwait(false);
        return true;
    }

    private Guid TenantId => tenant.TenantId
        ?? throw new MeetingsException(ErrorCodes.Unauthorized, 401, "Unauthorized", "No tenant on the request.");

    private async Task<MeetingBot> LoadAsync(Guid id, CancellationToken ct) =>
        await db.MeetingBots.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id, ct).ConfigureAwait(false)
        ?? throw MeetingsException.NotFound("Meeting bot");

    /// <summary>
    /// Moves <paramref name="bot"/> from the state it was read in to <paramref name="to"/>. Same state: no-op. Not allowed
    /// by the state machine, or changed meanwhile by someone else: logged and ignored (false).
    /// </summary>
    private async Task<bool> MoveAsync(MeetingBot bot, MeetingBotState to, string? detail, CancellationToken ct)
    {
        var from = bot.Status;
        if (from == to)
        {
            return false;
        }

        if (!MeetingBotStateMachine.CanMove(from, to))
        {
            LogInvalid(bot.Id, from, to);
            return false;
        }

        var now = clock.GetUtcNow();
        var final = MeetingBotStateMachine.IsFinal(to);
        DateTimeOffset? admitted = to == MeetingBotState.In_call ? now : null;
        DateTimeOffset? left = final ? now : null;
        string? reason = final ? detail ?? (to == MeetingBotState.Left ? "meeting_ended" : "provider_fatal") : null;
        var changed = await db.MeetingBots.Where(b => b.Id == bot.Id && b.Status == from)
            .ExecuteUpdateAsync(s => s
                .SetProperty(b => b.Status, to)
                .SetProperty(b => b.StatusChangedAt, now)
                .SetProperty(b => b.AdmittedAt, b => b.AdmittedAt ?? admitted)
                .SetProperty(b => b.LeftAt, b => b.LeftAt ?? left)
                .SetProperty(b => b.LeaveReason, b => b.LeaveReason ?? reason), ct)
            .ConfigureAwait(false);
        if (changed == 0)
        {
            LogRace(bot.Id, from, to);
            return false;
        }

        LogMoved(bot.Id, from, to);
        metrics.Moved(bot.Platform, from, to, now - bot.StatusChangedAt);
        await AfterMoveAsync(bot, from, to, detail, now, ct).ConfigureAwait(false);
        return true;
    }

    private async Task AfterMoveAsync(MeetingBot bot, MeetingBotState from, MeetingBotState to, string? detail,
        DateTimeOffset now, CancellationToken ct)
    {
        if (MeetingBotStateMachine.IsFinal(to))
        {
            await _core.FailUnassignedSessionAsync(bot.SessionId,
                ContractEnums.Wire(to == MeetingBotState.Left ? EndReason.Meeting_ended : EndReason.Worker_error), now, ct)
                .ConfigureAwait(false);
        }

        if (to == MeetingBotState.Waiting_room)
        {
            await scheduler.ScheduleWaitingRoomCheckAsync(bot.TenantId, bot.Id, now + options.Value.WaitingRoomTimeout, ct)
                .ConfigureAwait(false);
        }

        await relay.BotMovedAsync(bot, to, detail, ct).ConfigureAwait(false);
        try
        {
            await events.PublishStateAsync(new MeetingBotStateChanged(now, bot.SessionId, detail, from, bot.Id,
                Guid.CreateVersion7(), 1, now, bot.SessionId, bot.TenantId, to), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // The row is the truth; a lost state event is logged, not retried.
            LogPublishFailed(bot.Id, ex.GetType().Name);
        }
    }

    private MeetingCommand Command(MeetingCommandCommand command)
    {
        var now = clock.GetUtcNow();
        return new MeetingCommand(MeetingCommandBy.Api, command, null, Guid.CreateVersion7(), 1, now);
    }

    /// <summary>The stage page the provider bot shows (apps/stage). Its room token is added with worker assignment.</summary>
    private Uri StageUrl(Guid meetingBotId) =>
        new(new Uri(options.Value.PublicBaseUrl.TrimEnd('/') + "/"), $"stage/?meeting_bot_id={meetingBotId}");

    private static string? Truncate(string? value, int max) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim().Length > max ? value.Trim()[..max] : value.Trim();

    private static JsonDocument? BuyerContext(JsonElement? element) =>
        element is { ValueKind: JsonValueKind.Object } value ? JsonDocument.Parse(value.GetRawText()) : null;

    [LoggerMessage(Level = LogLevel.Information, Message = "Meeting bot {MeetingBotId} created ({Platform}, join now: {JoinNow})")]
    private partial void LogCreated(Guid meetingBotId, string platform, bool joinNow);

    [LoggerMessage(Level = LogLevel.Information, Message = "Meeting bot {MeetingBotId} {From} -> {To}")]
    private partial void LogMoved(Guid meetingBotId, MeetingBotState from, MeetingBotState to);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Meeting bot {MeetingBotId}: invalid transition {From} -> {To} ignored")]
    private partial void LogInvalid(Guid meetingBotId, MeetingBotState from, MeetingBotState to);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Meeting bot {MeetingBotId}: {From} -> {To} ignored, the bot changed meanwhile")]
    private partial void LogRace(Guid meetingBotId, MeetingBotState from, MeetingBotState to);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Meeting bot {MeetingBotId}: provider error {Error}")]
    private partial void LogProviderError(Guid meetingBotId, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Meeting bot {MeetingBotId}: state event not published ({Error})")]
    private partial void LogPublishFailed(Guid meetingBotId, string error);
}
