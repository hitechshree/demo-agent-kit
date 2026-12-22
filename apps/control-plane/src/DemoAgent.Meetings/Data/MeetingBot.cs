using System.Text.Json;
using DemoAgent.Shared.Contracts;

namespace DemoAgent.Meetings.Data;

/// <summary>
/// A meeting bot (meetings.meeting_bots). The meeting URL is stored only encrypted (<see cref="MeetingUrlEnc"/>) and
/// is deleted 24 h after the bot left. State changes go through <c>MeetingBotService</c> as conditional updates.
/// </summary>
public sealed class MeetingBot
{
    private MeetingBot()
    {
    }

    public Guid Id { get; private set; }
    public Guid TenantId { get; private set; }
    public Guid SessionId { get; private set; }
    public string Platform { get; private set; } = "";
    public byte[]? MeetingUrlEnc { get; private set; }
    public string Provider { get; private set; } = "";
    public string? ProviderBotId { get; private set; }
    public string BotName { get; private set; } = "";
    public DateTimeOffset? ScheduledJoinAt { get; private set; }
    public MeetingBotState Status { get; private set; }
    public DateTimeOffset StatusChangedAt { get; private set; }
    public Guid? RequestedBy { get; private set; }
    public DateTimeOffset? AdmittedAt { get; private set; }
    public DateTimeOffset? LeftAt { get; private set; }
    public string? LeaveReason { get; private set; }
    public bool RecordingAllowed { get; private set; }
    public JsonDocument? BuyerContext { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>Entry point that created the bot: api, slack, calendar or widget (ADR 0034).</summary>
    public string Source { get; private set; } = BotSources.Api;

    /// <summary>Meeting title from the calendar event, if any. Never the meeting URL.</summary>
    public string? Title { get; private set; }

    public static MeetingBot Create(Guid tenantId, Guid sessionId, string platform, byte[] meetingUrlEnc, string provider,
        string botName, DateTimeOffset? scheduledJoinAt, Guid? requestedBy, bool recordingAllowed, JsonDocument? buyerContext,
        DateTimeOffset now, string source = BotSources.Api, string? title = null)
    {
        ArgumentNullException.ThrowIfNull(meetingUrlEnc);
        return new MeetingBot
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            SessionId = sessionId,
            Platform = platform,
            MeetingUrlEnc = meetingUrlEnc,
            Provider = provider,
            BotName = botName,
            ScheduledJoinAt = scheduledJoinAt,
            Status = MeetingBotState.Scheduled,
            StatusChangedAt = now,
            RequestedBy = requestedBy,
            RecordingAllowed = recordingAllowed,
            BuyerContext = buyerContext,
            CreatedAt = now,
            Source = source,
            Title = title,
        };
    }
}
