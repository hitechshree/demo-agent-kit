namespace DemoAgent.Meetings.Data;

/// <summary>
/// A user's calendar (meetings.calendar_connections). OAuth tokens live only in the secret store under
/// <see cref="TokenRef"/> (ADR 0034).
/// </summary>
public sealed class CalendarConnection
{
    private CalendarConnection()
    {
    }

    public Guid Id { get; private set; }
    public Guid TenantId { get; private set; }
    public Guid UserId { get; private set; }
    public string Provider { get; private set; } = "";
    public string TokenRef { get; private set; } = "";
    public string AutoJoinRule { get; private set; } = AutoJoinRules.InvitedAgentAddress;
    public Guid? AppId { get; private set; }
    public string Status { get; private set; } = CalendarStatuses.Active;
    public DateTimeOffset? LastSyncedAt { get; private set; }
    public string? LastError { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    public static CalendarConnection Create(Guid tenantId, Guid userId, string provider, DateTimeOffset now)
    {
        var id = Guid.CreateVersion7();
        return new CalendarConnection
        {
            Id = id,
            TenantId = tenantId,
            UserId = userId,
            Provider = provider,
            TokenRef = $"tenant/{tenantId}/calendar/{id}",
            CreatedAt = now,
        };
    }

    public void Configure(string autoJoinRule, Guid? appId)
    {
        AutoJoinRule = autoJoinRule;
        AppId = appId;
    }

    public void Reconnected()
    {
        Status = CalendarStatuses.Active;
        LastError = null;
    }

    public void Synced(DateTimeOffset at)
    {
        Status = CalendarStatuses.Active;
        LastSyncedAt = at;
        LastError = null;
    }

    public void Failed(string status, string error)
    {
        Status = status;
        LastError = error.Length > 200 ? error[..200] : error;
    }
}
