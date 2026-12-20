using DemoAgent.Meetings.Api;
using DemoAgent.Meetings.Data;
using DemoAgent.Shared.Secrets;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DemoAgent.Meetings.EntryPoints.Calendar;

/// <summary>
/// Polls one calendar connection (task 2.5): refreshes the access token when needed, lists the next
/// CALENDAR_LOOKAHEAD_HOURS of events, schedules a bot for each event that matches the auto-join rule (one per
/// event; a moved event moves its bot), and cancels bots of events that were cancelled, deleted or no longer match.
/// Runs in the connection's tenant scope. Provider failures are stored as a short code on the connection.
/// </summary>
public sealed partial class CalendarSync(
    MeetingsDb db, CalendarProviders providers, ISecretStore secrets, MeetingBotService bots, AgentAddress agentAddress,
    IOptions<MeetingsOptions> options, TimeProvider clock, ILogger<CalendarSync> logger)
{
    public static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(2);

    public async Task<CalendarSyncResult> SyncAsync(Guid connectionId, CancellationToken ct)
    {
        var connection = await db.CalendarConnections.FirstOrDefaultAsync(c => c.Id == connectionId, ct).ConfigureAwait(false)
            ?? throw MeetingsException.NotFound("Calendar connection");
        var now = clock.GetUtcNow();
        IReadOnlyList<CalendarEventInfo> events;
        try
        {
            var provider = providers.Get(connection.Provider);
            var token = await AccessTokenAsync(provider, connection, now, ct).ConfigureAwait(false);
            events = await provider.ListEventsAsync(token, now, now + TimeSpan.FromHours(Math.Clamp(options.Value.CalendarLookaheadHours, 1, 168)),
                ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is CalendarProviderException or HttpRequestException or TaskCanceledException
                                   && !ct.IsCancellationRequested)
        {
            var provider = ex as CalendarProviderException;
            connection.Failed(provider?.Revoked == true ? CalendarStatuses.Revoked : CalendarStatuses.Error,
                provider?.Code ?? ex.GetType().Name);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            LogFailed(connection.Id, connection.LastError ?? "");
            return new CalendarSyncResult(0, 0, 0, connection.Status);
        }

        var (scheduled, cancelled) = await ApplyAsync(connection, events, now, ct).ConfigureAwait(false);
        connection.Synced(now);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        LogSynced(connection.Id, events.Count, scheduled, cancelled);
        return new CalendarSyncResult(events.Count, scheduled, cancelled, connection.Status);
    }

    private async Task<string> AccessTokenAsync(ICalendarProvider provider, CalendarConnection connection, DateTimeOffset now,
        CancellationToken ct)
    {
        var tokens = CalendarTokens.FromSecret(await secrets.GetAsync(connection.TokenRef, ct).ConfigureAwait(false))
            ?? throw new CalendarProviderException("no_tokens", revoked: true);
        if (tokens.ExpiresAt > now + RefreshMargin)
        {
            return tokens.AccessToken;
        }

        if (tokens.RefreshToken is null)
        {
            throw new CalendarProviderException("no_refresh_token", revoked: true);
        }

        var refreshed = await provider.RefreshAsync(tokens.RefreshToken, ct).ConfigureAwait(false);
        await secrets.SetAsync(connection.TokenRef, refreshed.ToSecret(), ct).ConfigureAwait(false);
        return refreshed.AccessToken;
    }

    private async Task<(int Scheduled, int Cancelled)> ApplyAsync(CalendarConnection connection,
        IReadOnlyList<CalendarEventInfo> events, DateTimeOffset now, CancellationToken ct)
    {
        var agent = await agentAddress.ResolveAsync(connection.TenantId, ct).ConfigureAwait(false);
        var owner = await new CoreRecords(db).UserEmailAsync(connection.UserId, ct).ConfigureAwait(false);
        var known = await db.CalendarEvents.Where(e => e.ConnectionId == connection.Id && e.StartsAt >= now - TimeSpan.FromMinutes(1))
            .ToDictionaryAsync(e => e.ProviderEventId, StringComparer.Ordinal, ct).ConfigureAwait(false);
        int scheduled = 0, cancelled = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in events.Where(e => e.Id.Length <= 1024))
        {
            seen.Add(item.Id);
            var url = AutoJoinDecision.Evaluate(item, connection.AutoJoinRule, agent, owner, now);
            known.TryGetValue(item.Id, out var row);
            if (url is null)
            {
                cancelled += await CancelAsync(row, ct).ConfigureAwait(false);
                continue;
            }

            if (row is not null && SameStart(row.StartsAt, item.Start) && row.MeetingBotId is not null)
            {
                continue;
            }

            // New, or moved: the old bot (if still waiting) is cancelled and the row is reused for the new one.
            cancelled += await CancelBotAsync(row, ct).ConfigureAwait(false);
            if (await CreateAsync(connection, item, url, ct).ConfigureAwait(false) is not { } botId)
            {
                if (row is not null)
                {
                    db.CalendarEvents.Remove(row);
                }

                continue;
            }

            if (row is null)
            {
                db.CalendarEvents.Add(CalendarEvent.Create(connection.TenantId, connection.Id, item.Id, item.Start, botId, now));
            }
            else
            {
                row.Rescheduled(item.Start, botId);
            }

            scheduled++;
        }

        // Events that disappeared from the window (deleted) lose their bot too.
        foreach (var (id, row) in known)
        {
            if (!seen.Contains(id))
            {
                cancelled += await CancelAsync(row, ct).ConfigureAwait(false);
            }
        }

        return (scheduled, cancelled);
    }

    private async Task<Guid?> CreateAsync(CalendarConnection connection, CalendarEventInfo item, string url, CancellationToken ct)
    {
        try
        {
            var appId = connection.AppId ?? await DefaultAppAsync(ct).ConfigureAwait(false);
            var created = await bots.CreateAsync(new CreateBotRequest(url, appId, null, item.Start, null, false),
                new BotOrigin(connection.UserId, BotSources.Calendar, item.Title), ct).ConfigureAwait(false);
            return created.MeetingBotId;
        }
        catch (MeetingsException ex)
        {
            // For example no app or no published map: try again at the next poll.
            LogNotScheduled(connection.Id, ex.Code);
            return null;
        }
    }

    /// <summary>The database keeps microseconds, providers may send finer ticks: a move is never sub-second.</summary>
    public static bool SameStart(DateTimeOffset stored, DateTimeOffset reported) =>
        (stored - reported).Duration() < TimeSpan.FromSeconds(1);

    private async Task<Guid?> DefaultAppAsync(CancellationToken ct)
    {
        var apps = await new CoreRecords(db).SomeAppsAsync(ct).ConfigureAwait(false);
        return apps.Count == 1 ? apps[0] : null;
    }

    /// <summary>Cancels the row's bot if it has not joined yet and forgets the row; returns 1 when a bot was cancelled.</summary>
    private async Task<int> CancelAsync(CalendarEvent? row, CancellationToken ct)
    {
        if (row is null)
        {
            return 0;
        }

        var result = await CancelBotAsync(row, ct).ConfigureAwait(false);
        db.CalendarEvents.Remove(row);
        return result;
    }

    private async Task<int> CancelBotAsync(CalendarEvent? row, CancellationToken ct)
    {
        if (row?.MeetingBotId is not { } botId || (await bots.GetAsync(botId, ct).ConfigureAwait(false)).Status != "scheduled")
        {
            return 0;
        }

        await bots.LeaveAsync(botId, ct).ConfigureAwait(false);
        return 1;
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Calendar connection {ConnectionId} synced: {Events} events, {Scheduled} bots scheduled, {Cancelled} cancelled")]
    private partial void LogSynced(Guid connectionId, int events, int scheduled, int cancelled);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Calendar connection {ConnectionId} sync failed: {Code}")]
    private partial void LogFailed(Guid connectionId, string code);

    [LoggerMessage(Level = LogLevel.Information, Message = "Calendar connection {ConnectionId}: event not scheduled ({Code})")]
    private partial void LogNotScheduled(Guid connectionId, string code);
}
