using System.Text.Json;
using DemoAgent.Shared.Egress;
using StackExchange.Redis;

namespace DemoAgent.Orchestrator.Pool;

/// <summary>
/// Redis layout of 04-worker.md section 1: a ready worker sets <c>worker:&lt;id&gt;</c> (TTL 15 s) and adds itself to
/// <c>workers:ready:&lt;region&gt;</c> on every ready heartbeat (ADR 0014). SPOP hands each worker to exactly one
/// session even with several Orchestrator instances. Assignments live in the hash
/// <c>orchestrator:assignments:&lt;region&gt;</c> (session id -> record). Removing an assignment also drops the
/// session's egress grant <c>egress:session:&lt;id&gt;</c> (ADR 0044), in the same transaction.
/// </summary>
public sealed class RedisWorkerPool(IConnectionMultiplexer redis) : IWorkerPool
{
    private const int MaxSkips = 16;

    public static string ReadyKey(string region) => "workers:ready:" + region;

    public static string HeartbeatKey(string workerId) => "worker:" + workerId;

    public static string AssignmentsKey(string region) => "orchestrator:assignments:" + region;

    public Task<string?> TakeReadyAsync(string region, CancellationToken ct) => PopLiveAsync(redis.GetDatabase(), ReadyKey(region), ct);

    /// <summary>SPOPs members of <paramref name="setKey"/> until one has a live heartbeat key (or none is left).</summary>
    internal static async Task<string?> PopLiveAsync(IDatabase db, string setKey, CancellationToken ct)
    {
        for (var i = 0; i < MaxSkips; i++)
        {
            ct.ThrowIfCancellationRequested();
            var member = await db.SetPopAsync(setKey).WaitAsync(ct).ConfigureAwait(false);
            if (member.IsNullOrEmpty)
            {
                return null;
            }

            // An invalid id is dropped; an expired one re-adds itself with its next ready heartbeat.
            var workerId = member.ToString();
            if (WorkerIds.IsValid(workerId) && await db.KeyExistsAsync(HeartbeatKey(workerId)).WaitAsync(ct).ConfigureAwait(false))
            {
                return workerId;
            }
        }

        return null;
    }

    public Task<long> ReadyCountAsync(string region, CancellationToken ct) => redis.GetDatabase().SetLengthAsync(ReadyKey(region));

    public Task RecordAssignmentAsync(string region, WorkerAssignmentRecord assignment, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(assignment);
        return redis.GetDatabase().HashSetAsync(AssignmentsKey(region), assignment.SessionId.ToString(),
            JsonSerializer.Serialize(assignment));
    }

    public async Task<WorkerAssignmentRecord?> AssignmentAsync(string region, Guid sessionId, CancellationToken ct)
    {
        var value = await redis.GetDatabase().HashGetAsync(AssignmentsKey(region), sessionId.ToString()).ConfigureAwait(false);
        return value.IsNullOrEmpty ? null : Parse(value.ToString());
    }

    public async Task<IReadOnlyList<WorkerAssignmentRecord>> AssignmentsAsync(string region, CancellationToken ct)
    {
        var db = redis.GetDatabase();
        var records = new List<WorkerAssignmentRecord>();
        foreach (var entry in await db.HashGetAllAsync(AssignmentsKey(region)).ConfigureAwait(false))
        {
            if (Parse(entry.Value.ToString()) is { } record && record.SessionId.ToString() == entry.Name.ToString())
            {
                records.Add(record);
            }
            else
            {
                // A malformed entry would otherwise break every sweep.
                await db.HashDeleteAsync(AssignmentsKey(region), entry.Name).ConfigureAwait(false);
            }
        }

        return records;
    }

    public async Task RemoveAssignmentAsync(string region, Guid sessionId, CancellationToken ct)
    {
        var tx = redis.GetDatabase().CreateTransaction();
        _ = tx.HashDeleteAsync(AssignmentsKey(region), sessionId.ToString());
        _ = tx.KeyDeleteAsync(EgressKeys.SessionKey(sessionId));
        await tx.ExecuteAsync().WaitAsync(ct).ConfigureAwait(false);
    }

    public async Task<int> RemoveStaleReadyAsync(string region, CancellationToken ct)
    {
        var db = redis.GetDatabase();
        var removed = 0;
        foreach (var member in await db.SetMembersAsync(ReadyKey(region)).ConfigureAwait(false))
        {
            var id = member.ToString();
            if ((!WorkerIds.IsValid(id) || !await db.KeyExistsAsync(HeartbeatKey(id)).ConfigureAwait(false))
                && await db.SetRemoveAsync(ReadyKey(region), member).ConfigureAwait(false))
            {
                removed++;
            }
        }

        return removed;
    }

    public Task<bool> IsAliveAsync(string workerId, CancellationToken ct) => redis.GetDatabase().KeyExistsAsync(HeartbeatKey(workerId));

    private static WorkerAssignmentRecord? Parse(string json)
    {
        try
        {
            var record = JsonSerializer.Deserialize<WorkerAssignmentRecord>(json);
            return record is not null && WorkerIds.IsValid(record.WorkerId) ? record : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
