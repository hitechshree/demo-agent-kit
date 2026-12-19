using StackExchange.Redis;

namespace DemoAgent.Meetings.EntryPoints.Widget;

/// <summary><c>SET NX EX 86400</c> per visitor, shared by every Meetings replica.</summary>
public sealed class RedisVisitorDailyQuota(IConnectionMultiplexer redis) : IVisitorDailyQuota
{
    public const string KeyPrefix = "meetings:widget-join:";

    public async Task<TimeSpan?> TryTakeAsync(string key, CancellationToken ct)
    {
        var db = redis.GetDatabase();
        if (await db.StringSetAsync(KeyPrefix + key, "1", IVisitorDailyQuota.Window, When.NotExists).ConfigureAwait(false))
        {
            return null;
        }

        return await db.KeyTimeToLiveAsync(KeyPrefix + key).ConfigureAwait(false) ?? IVisitorDailyQuota.Window;
    }

    public Task ReleaseAsync(string key, CancellationToken ct) => redis.GetDatabase().KeyDeleteAsync(KeyPrefix + key);
}
