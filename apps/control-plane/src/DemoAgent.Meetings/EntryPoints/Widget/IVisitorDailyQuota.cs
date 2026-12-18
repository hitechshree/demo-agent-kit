namespace DemoAgent.Meetings.EntryPoints.Widget;

/// <summary>
/// One widget meeting join per visitor per rolling 24 h (task 2.5). Keys are hashes of tenant and visitor id; the
/// Gateway's per-address limits apply on top.
/// </summary>
public interface IVisitorDailyQuota
{
    public static readonly TimeSpan Window = TimeSpan.FromHours(24);

    /// <summary>Null when the visitor may go ahead (and the use is recorded); else how long until it may.</summary>
    Task<TimeSpan?> TryTakeAsync(string key, CancellationToken ct);

    /// <summary>Gives the use back (the bot could not be created).</summary>
    Task ReleaseAsync(string key, CancellationToken ct);
}
