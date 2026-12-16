using StackExchange.Redis;

namespace DemoAgent.Meetings.Webhooks;

/// <summary>One Redis key per event id (<c>SET NX EX 86400</c>), shared by every Meetings replica.</summary>
public sealed class RedisWebhookDeduplicator(IConnectionMultiplexer redis) : IWebhookDeduplicator
{
    public const string KeyPrefix = "meetings:hook:";

    public Task<bool> TryBeginAsync(string eventId, CancellationToken ct) =>
        redis.GetDatabase().StringSetAsync(KeyPrefix + eventId, "1", IWebhookDeduplicator.Window, When.NotExists);

    public Task ForgetAsync(string eventId, CancellationToken ct) => redis.GetDatabase().KeyDeleteAsync(KeyPrefix + eventId);
}
