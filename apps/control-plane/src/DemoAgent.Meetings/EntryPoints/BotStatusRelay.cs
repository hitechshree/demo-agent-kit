using DemoAgent.Meetings.Data;
using DemoAgent.Meetings.EntryPoints.Slack;
using DemoAgent.Shared.Contracts;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Meetings.EntryPoints;

/// <summary>
/// After a bot changes state, posts a short status line to every live subscription of that bot (Slack
/// <c>response_url</c>, at most 5 posts within 30 minutes). Best effort: a failed post is logged (type only) and never
/// fails the state change. Runs in the bot's tenant scope (RLS).
/// </summary>
public sealed partial class BotStatusRelay(MeetingsDb db, EntryPointProtector protector, ISlackPoster slack, TimeProvider clock,
    ILogger<BotStatusRelay> logger)
{
    public static readonly TimeSpan PostTimeout = TimeSpan.FromSeconds(5);

    public async Task BotMovedAsync(MeetingBot bot, MeetingBotState to, string? detail, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(bot);
        try
        {
            var now = clock.GetUtcNow();
            var subscriptions = await db.BotStatusSubscriptions.AsNoTracking()
                .Where(s => s.MeetingBotId == bot.Id && s.UsesLeft > 0 && s.ExpiresAt > now)
                .ToListAsync(ct).ConfigureAwait(false);
            var text = StatusText(bot.BotName, to, detail);
            foreach (var subscription in subscriptions)
            {
                await PostAsync(subscription, text, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogFailed(bot.Id, ex.GetType().Name);
        }
    }

    /// <summary>The line posted for a state. Never contains the meeting URL.</summary>
    public static string StatusText(string botName, MeetingBotState to, string? detail) => to switch
    {
        MeetingBotState.Scheduled => $"{botName} is scheduled for your meeting.",
        MeetingBotState.Joining => $"{botName} is joining the meeting...",
        MeetingBotState.Waiting_room => $"{botName} is in the waiting room. Please admit \"{botName}\".",
        MeetingBotState.In_call => $"{botName} joined the call.",
        MeetingBotState.Left => $"{botName} left the meeting{Reason(detail)}.",
        MeetingBotState.Failed => $"{botName} could not join the meeting{Reason(detail)}.",
        _ => $"{botName}: {to}",
    };

    private static string Reason(string? detail) => string.IsNullOrEmpty(detail) ? "" : $" ({detail.Replace('_', ' ')})";

    private async Task PostAsync(BotStatusSubscription subscription, string text, CancellationToken ct)
    {
        // Claim one use first, so two concurrent state changes never exceed Slack's limit.
        var claimed = await db.BotStatusSubscriptions.Where(s => s.Id == subscription.Id && s.UsesLeft > 0)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.UsesLeft, x => x.UsesLeft - 1), ct).ConfigureAwait(false);
        if (claimed == 0)
        {
            return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(PostTimeout);
        try
        {
            await slack.PostAsync(protector.UnprotectResponseUrl(subscription.TargetEnc), text, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Security.Cryptography.CryptographicException
                                   && !ct.IsCancellationRequested)
        {
            LogPostFailed(subscription.MeetingBotId, ex.GetType().Name);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Status relay for meeting bot {MeetingBotId} failed: {Error}")]
    private partial void LogFailed(Guid meetingBotId, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Slack status post for meeting bot {MeetingBotId} failed: {Error}")]
    private partial void LogPostFailed(Guid meetingBotId, string error);
}
