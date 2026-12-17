using DemoAgent.Meetings.Data;
using DemoAgent.Shared.Tenancy;
using Microsoft.Extensions.Options;

namespace DemoAgent.Meetings.Scheduling;

/// <summary>
/// The durable side of scheduling: finds due joins and overdue waiting rooms across tenants (ops role) and handles each
/// in its own scope under its tenant, then deletes meeting URLs of bots that left more than 24 h ago (02-database.md
/// section 4). Lost one-shot triggers (restart) are caught here; duplicate work is harmless because every state
/// change is conditional.
/// </summary>
public sealed partial class MeetingSweep(OpsStore ops, IServiceScopeFactory scopes, IOptions<MeetingsOptions> options,
    TimeProvider clock, ILogger<MeetingSweep> logger)
{
    public static readonly TimeSpan UrlRetention = TimeSpan.FromHours(24);

    public async Task<SweepResult> RunAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var joins = await ops.DueJoinsAsync(now + IMeetingScheduler.JoinLead, ct).ConfigureAwait(false);
        foreach (var bot in joins)
        {
            await ForTenantAsync(bot, (service, id) => service.JoinAsync(id, ct)).ConfigureAwait(false);
        }

        var waiting = await ops.WaitingSinceAsync(now - options.Value.WaitingRoomTimeout, ct).ConfigureAwait(false);
        foreach (var bot in waiting)
        {
            await ForTenantAsync(bot, (service, id) => service.CheckWaitingRoomAsync(id, ct)).ConfigureAwait(false);
        }

        var purged = await ops.PurgeMeetingUrlsAsync(now - UrlRetention, ct).ConfigureAwait(false);
        if (purged > 0)
        {
            LogPurged(purged);
        }

        await ops.PurgeEntryPointRowsAsync(now, ct).ConfigureAwait(false);
        return new SweepResult(joins.Count, waiting.Count, purged);
    }

    private async Task ForTenantAsync(TenantBot bot, Func<MeetingBotService, Guid, Task> work)
    {
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            scope.ServiceProvider.GetRequiredService<TenantContext>().Set(bot.TenantId);
            try
            {
                await work(scope.ServiceProvider.GetRequiredService<MeetingBotService>(), bot.BotId).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One bad bot must not stop the sweep for the others.
                LogFailed(bot.BotId, ex.GetType().Name);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted {Count} meeting URLs past the 24 h retention")]
    private partial void LogPurged(int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Sweep of meeting bot {MeetingBotId} failed: {Error}")]
    private partial void LogFailed(Guid meetingBotId, string error);
}

public sealed record SweepResult(int Joins, int WaitingRooms, int UrlsPurged);
