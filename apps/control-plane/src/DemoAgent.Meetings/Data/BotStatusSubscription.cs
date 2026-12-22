namespace DemoAgent.Meetings.Data;

/// <summary>
/// Where a bot's state changes are posted (meetings.bot_status_subscriptions): a Slack <c>response_url</c>, encrypted
/// because it is a bearer secret; Slack accepts 5 posts within 30 minutes.
/// </summary>
public sealed class BotStatusSubscription
{
    public const string SlackResponseUrl = "slack_response_url";

    private BotStatusSubscription()
    {
    }

    public Guid Id { get; private set; }
    public Guid TenantId { get; private set; }
    public Guid MeetingBotId { get; private set; }
    public string Kind { get; private set; } = SlackResponseUrl;
    public byte[] TargetEnc { get; private set; } = [];
    public int UsesLeft { get; private set; }
    public DateTimeOffset ExpiresAt { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    public static BotStatusSubscription Create(Guid tenantId, Guid meetingBotId, string kind, byte[] targetEnc, int uses,
        DateTimeOffset expiresAt, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        MeetingBotId = meetingBotId,
        Kind = kind,
        TargetEnc = targetEnc,
        UsesLeft = uses,
        ExpiresAt = expiresAt,
        CreatedAt = now,
    };
}
