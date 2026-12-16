using System.Text.Json;
using StackExchange.Redis;

namespace DemoAgent.Shared.Egress;

/// <summary><see cref="IEgressAllowlistStore"/> over Redis hashes in the <see cref="EgressKeys"/> layout.</summary>
public sealed class RedisEgressAllowlistStore(IConnectionMultiplexer redis) : IEgressAllowlistStore
{
    public async Task GrantSessionAsync(Guid sessionId, Guid appId, IReadOnlyList<string> urlAllowlist, string proxyToken,
        int maxMinutes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(urlAllowlist);
        ArgumentException.ThrowIfNullOrEmpty(proxyToken);
        var key = EgressKeys.SessionKey(sessionId);
        var tx = redis.GetDatabase().CreateTransaction();
        // DEL first: a re-grant never keeps a field of an older grant.
        _ = tx.KeyDeleteAsync(key);
        _ = tx.HashSetAsync(key,
        [
            new HashEntry(EgressKeys.TokenSha256Field, EgressKeys.TokenSha256(proxyToken)),
            new HashEntry(EgressKeys.AppIdField, appId.ToString("D")),
            new HashEntry(EgressKeys.UrlAllowlistField, Json(urlAllowlist)),
        ]);
        _ = tx.KeyExpireAsync(key, EgressKeys.SessionTtl(maxMinutes));
        await Commit(tx, ct).ConfigureAwait(false);
    }

    public Task RevokeSessionAsync(Guid sessionId, CancellationToken ct) =>
        redis.GetDatabase().KeyDeleteAsync(EgressKeys.SessionKey(sessionId)).WaitAsync(ct);

    public async Task PublishAppAsync(Guid appId, IReadOnlyList<string> urlAllowlist, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(urlAllowlist);
        var key = EgressKeys.AppKey(appId);
        var tx = redis.GetDatabase().CreateTransaction();
        _ = tx.HashSetAsync(key, EgressKeys.UrlAllowlistField, Json(urlAllowlist));
        _ = tx.KeyExpireAsync(key, EgressKeys.AppTtl);
        await Commit(tx, ct).ConfigureAwait(false);
    }

    private static string Json(IReadOnlyList<string> globs) => JsonSerializer.Serialize(globs);

    private static async Task Commit(ITransaction tx, CancellationToken ct)
    {
        if (!await tx.ExecuteAsync().WaitAsync(ct).ConfigureAwait(false))
        {
            throw new RedisException("The egress allowlist transaction was not committed.");
        }
    }
}
