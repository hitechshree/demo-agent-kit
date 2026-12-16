using DemoAgent.Meetings.Data;

namespace DemoAgent.Meetings.EntryPoints.Calendar;

/// <summary>A calendar connection as the API shows it: never tokens or the secret reference.</summary>
public sealed record CalendarConnectionView(
    Guid Id, Guid UserId, string Provider, string AutoJoinRule, Guid? AppId, string Status, DateTimeOffset? LastSyncedAt,
    string? LastError, DateTimeOffset CreatedAt, bool Mine)
{
    public static CalendarConnectionView From(CalendarConnection c, Guid? currentUser)
    {
        ArgumentNullException.ThrowIfNull(c);
        return new CalendarConnectionView(c.Id, c.UserId, c.Provider, c.AutoJoinRule, c.AppId, c.Status, c.LastSyncedAt,
            c.LastError, c.CreatedAt, c.UserId == currentUser);
    }
}
