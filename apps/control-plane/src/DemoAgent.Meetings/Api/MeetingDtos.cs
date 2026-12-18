using System.Text.Json;
using DemoAgent.Meetings.Data;
using DemoAgent.Meetings.Domain;

namespace DemoAgent.Meetings.Api;

/// <summary>POST /v1/meetings/bots body (03-api.md section 4.4). The tenant comes from the token, never the body.</summary>
public sealed record CreateBotRequest(
    string? MeetingUrl, Guid? AppId, Guid? PersonaId, DateTimeOffset? JoinAt, JsonElement? BuyerContext, bool Recording)
{
    /// <summary>Never prints the meeting URL.</summary>
    public override string ToString() => $"CreateBotRequest {{ AppId = {AppId}, JoinAt = {JoinAt} }}";
}

public sealed record CreateBotResponse(Guid MeetingBotId, Guid SessionId, string Status);

/// <summary>A bot as the API shows it: never the meeting URL.</summary>
public sealed record BotView(
    Guid MeetingBotId, Guid SessionId, string Platform, string Status, string BotName, DateTimeOffset? ScheduledJoinAt,
    DateTimeOffset StatusChangedAt, DateTimeOffset? AdmittedAt, DateTimeOffset? LeftAt, string? LeaveReason,
    bool Recording, DateTimeOffset CreatedAt, string Source, string? Title)
{
    public static BotView From(MeetingBot bot)
    {
        ArgumentNullException.ThrowIfNull(bot);
        return new BotView(bot.Id, bot.SessionId, bot.Platform, MeetingBotStates.ToWire(bot.Status), bot.BotName,
            bot.ScheduledJoinAt, bot.StatusChangedAt, bot.AdmittedAt, bot.LeftAt, bot.LeaveReason, bot.RecordingAllowed,
            bot.CreatedAt, bot.Source, bot.Title);
    }
}

/// <summary>GET /v1/meetings/bots: newest first.</summary>
public sealed record BotList(IReadOnlyList<BotView> Items);
