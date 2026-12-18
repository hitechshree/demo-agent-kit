namespace DemoAgent.Integrations.Webhooks;

/// <summary>Outbound webhook event types (03-api.md section 5).</summary>
public static class WebhookEvents
{
    public const string SessionStarted = "session.started";
    public const string SessionEnded = "session.ended";
    public const string BriefReady = "brief.ready";
    public const string MeetingBooked = "meeting.booked";
    public const string MeetingBotState = "meeting.bot_state";

    public static readonly IReadOnlyList<string> All = [SessionStarted, SessionEnded, BriefReady, MeetingBooked, MeetingBotState];

    /// <summary>Header names sent with every delivery.</summary>
    public const string SignatureHeader = "X-DemoAgent-Signature";
    public const string EventHeader = "X-DemoAgent-Event";
    public const string DeliveryHeader = "X-DemoAgent-Delivery";
}
