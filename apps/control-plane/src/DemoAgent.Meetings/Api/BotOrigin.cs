using DemoAgent.Meetings.Data;

namespace DemoAgent.Meetings.Api;

/// <summary>
/// Who and what created a bot. <see cref="DeferJoin"/>: an immediate join is handed to the scheduler instead of
/// calling the provider inside the request (Slack must be answered within 3 s; ADR 0034).
/// </summary>
public sealed record BotOrigin(Guid? RequestedBy, string Source, string? Title = null, bool DeferJoin = false)
{
    public static BotOrigin Api(Guid? requestedBy) => new(requestedBy, BotSources.Api);
}
