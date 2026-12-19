using DemoAgent.Meetings.Api;
using DemoAgent.Meetings.Data;
using DemoAgent.Meetings.Domain;
using DemoAgent.Shared.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Meetings.EntryPoints.Slack;

/// <summary>
/// Handles <c>/demo-agent join</c> (task 2.5): maps the Slack workspace to its tenant (linked in the admin console),
/// picks the app, creates the bot with a deferred join (Slack wants an answer within 3 s) and subscribes the command's
/// <c>response_url</c> to the bot's state changes. Returns the ephemeral reply text. Any member of a linked
/// workspace may send the agent (ADR 0034).
/// </summary>
public sealed partial class SlackCommandService(OpsStore ops, TenantContext tenant, MeetingsDb db, MeetingBotService bots,
    EntryPointProtector protector, SlackHosts hosts, TimeProvider clock, ILogger<SlackCommandService> logger)
{
    public const int ResponseUrlUses = 5;
    public static readonly TimeSpan ResponseUrlLifetime = TimeSpan.FromMinutes(30);

    public async Task<string> HandleAsync(SlackRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await ops.FindSlackTenantAsync(request.TeamId, ct).ConfigureAwait(false) is not { } tenantId)
        {
            LogUnlinked();
            return "This Slack workspace is not linked to a Demo Agent account. An admin can link it in the admin console (Meetings > Settings).";
        }

        tenant.Set(tenantId);
        var command = SlackCommand.Parse(request.Text);
        if (command.Verb == SlackCommand.Help)
        {
            return SlackCommand.Usage;
        }

        if (command.Error is { } error)
        {
            return error;
        }

        var settings = await db.EntrySettings.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        var appId = await ResolveAppAsync(command.AppName, settings.SlackDefaultAppId, ct).ConfigureAwait(false);
        if (appId.Error is { } appError)
        {
            return appError;
        }

        var now = clock.GetUtcNow();
        var zone = SlackSchedule.Zone(settings.SlackTimezone);
        DateTimeOffset? joinAt = command.At is { } at ? SlackSchedule.NextOccurrence(at, zone, now) : null;
        CreateBotResponse created;
        try
        {
            created = await bots.CreateAsync(new CreateBotRequest(command.MeetingUrl, appId.Id, null, joinAt, null, false),
                new BotOrigin(null, BotSources.Slack, DeferJoin: true), ct).ConfigureAwait(false);
        }
        catch (MeetingsException ex)
        {
            return Explain(ex);
        }

        await SubscribeAsync(tenantId, created.MeetingBotId, request.ResponseUrl, now, ct).ConfigureAwait(false);
        var bot = await bots.GetAsync(created.MeetingBotId, ct).ConfigureAwait(false);
        LogCreated(created.MeetingBotId);
        var platform = PlatformName(bot.Platform);
        return joinAt is { } when
            ? $"{bot.BotName} will join your {platform} meeting at {TimeZoneInfo.ConvertTime(when, zone):yyyy-MM-dd HH:mm} ({zone.Id}). I will post updates here."
            : $"Sending {bot.BotName} to your {platform} meeting now. I will post updates here.";
    }

    private async Task<(Guid? Id, string? Error)> ResolveAppAsync(string? name, Guid? defaultApp, CancellationToken ct)
    {
        var core = new CoreRecords(db);
        if (name is not null)
        {
            var named = await core.AppsNamedAsync(name, ct).ConfigureAwait(false);
            return named.Count switch
            {
                1 => (named[0], null),
                0 => (null, "I could not find an app with that name."),
                _ => (null, "Several apps have that name; rename one in the admin console."),
            };
        }

        if (defaultApp is { } id)
        {
            return (id, null);
        }

        var apps = await core.SomeAppsAsync(ct).ConfigureAwait(false);
        return apps.Count == 1
            ? (apps[0], null)
            : (null, "Which app should the agent show? Add `app <name>`, or set a default app in the admin console.");
    }

    private async Task SubscribeAsync(Guid tenantId, Guid botId, string? responseUrl, DateTimeOffset now, CancellationToken ct)
    {
        if (!Uri.TryCreate(responseUrl, UriKind.Absolute, out var url) || !hosts.Allows(url))
        {
            LogNoResponseUrl(botId);
            return;
        }

        db.BotStatusSubscriptions.Add(BotStatusSubscription.Create(tenantId, botId, BotStatusSubscription.SlackResponseUrl,
            protector.ProtectResponseUrl(url), ResponseUrlUses, now + ResponseUrlLifetime, now));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    private static string Explain(MeetingsException ex) =>
        ex.Errors is { Count: > 0 } errors
            ? string.Join(" ", errors.SelectMany(e => e.Value))
            : ex.Detail ?? ex.Message;

    public static string PlatformName(string platform) => platform switch
    {
        MeetingPlatforms.Zoom => "Zoom",
        MeetingPlatforms.Teams => "Microsoft Teams",
        MeetingPlatforms.Meet => "Google Meet",
        _ => platform,
    };

    [LoggerMessage(Level = LogLevel.Information, Message = "Slack command from an unlinked workspace")]
    private partial void LogUnlinked();

    [LoggerMessage(Level = LogLevel.Information, Message = "Slack command created meeting bot {MeetingBotId}")]
    private partial void LogCreated(Guid meetingBotId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Slack command for meeting bot {MeetingBotId} had no usable response URL")]
    private partial void LogNoResponseUrl(Guid meetingBotId);
}
