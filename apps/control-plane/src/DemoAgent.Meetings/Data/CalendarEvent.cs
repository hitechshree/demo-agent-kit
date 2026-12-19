namespace DemoAgent.Meetings.Data;

/// <summary>A calendar event that matched the auto-join rule and the bot made for it (meetings.calendar_events).</summary>
public sealed class CalendarEvent
{
    private CalendarEvent()
    {
    }

    public Guid Id { get; private set; }
    public Guid TenantId { get; private set; }
    public Guid ConnectionId { get; private set; }
    public string ProviderEventId { get; private set; } = "";
    public DateTimeOffset StartsAt { get; private set; }
    public Guid? MeetingBotId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    public static CalendarEvent Create(Guid tenantId, Guid connectionId, string providerEventId, DateTimeOffset startsAt,
        Guid meetingBotId, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        ConnectionId = connectionId,
        ProviderEventId = providerEventId,
        StartsAt = startsAt,
        MeetingBotId = meetingBotId,
        CreatedAt = now,
    };

    public void Rescheduled(DateTimeOffset startsAt, Guid meetingBotId)
    {
        StartsAt = startsAt;
        MeetingBotId = meetingBotId;
    }
}
