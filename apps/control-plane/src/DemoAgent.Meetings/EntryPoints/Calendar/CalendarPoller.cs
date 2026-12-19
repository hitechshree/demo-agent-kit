using DemoAgent.Meetings.Data;
using DemoAgent.Shared.Tenancy;
using Microsoft.Extensions.Options;

namespace DemoAgent.Meetings.EntryPoints.Calendar;

/// <summary>
/// Polling instead of push notifications (ADR 0034): every CALENDAR_POLL_INTERVAL_MIN the connections not synced for
/// that long are found across tenants (ops role) and each is synced in its own scope under its tenant.
/// </summary>
public sealed partial class CalendarPoller(OpsStore ops, IServiceScopeFactory scopes, IOptions<MeetingsOptions> options,
    TimeProvider clock, ILogger<CalendarPoller> logger)
{
    public TimeSpan Interval => TimeSpan.FromMinutes(Math.Clamp(options.Value.CalendarPollIntervalMinutes, 1, 60));

    public async Task<int> RunAsync(CancellationToken ct)
    {
        // A little slack so a connection synced just under one interval ago is not skipped until the next round.
        var due = await ops.CalendarConnectionsToPollAsync(clock.GetUtcNow() - Interval + TimeSpan.FromSeconds(30), ct)
            .ConfigureAwait(false);
        foreach (var connection in due)
        {
            var scope = scopes.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                scope.ServiceProvider.GetRequiredService<TenantContext>().Set(connection.TenantId);
                try
                {
                    await scope.ServiceProvider.GetRequiredService<CalendarSync>().SyncAsync(connection.BotId, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    LogFailed(connection.BotId, ex.GetType().Name);
                }
            }
        }

        return due.Count;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Calendar poll of connection {ConnectionId} failed: {Error}")]
    private partial void LogFailed(Guid connectionId, string error);
}
