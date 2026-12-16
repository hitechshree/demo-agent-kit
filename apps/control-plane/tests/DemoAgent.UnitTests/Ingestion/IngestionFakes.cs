extern alias ingestion;
using System.Text;
using ingestion::DemoAgent.Ingestion;
using ingestion::DemoAgent.Ingestion.Data;
using ingestion::DemoAgent.Ingestion.Fetching;

namespace DemoAgent.UnitTests.Ingestion;

/// <summary>Serves fixed resources by URL; unknown URLs fail like a 404.</summary>
internal sealed class FakeFetcher : IResourceFetcher
{
    private readonly Dictionary<Uri, FetchedResource> _resources = [];

    public List<Uri> Requested { get; } = [];

    public FakeFetcher Add(string url, string mediaType, string body) =>
        Add(url, mediaType, Encoding.UTF8.GetBytes(body));

    public FakeFetcher Add(string url, string mediaType, byte[] body)
    {
        var uri = new Uri(url);
        _resources[uri] = new FetchedResource(uri, mediaType, body);
        return this;
    }

    public Task<FetchedResource> FetchAsync(Uri uri, Func<Uri, bool> inScope, CancellationToken ct)
    {
        Requested.Add(uri);
        if (!inScope(uri))
        {
            throw new IngestionException("A page or redirect pointed outside the allowed site.");
        }

        return _resources.TryGetValue(uri, out var resource)
            ? Task.FromResult(resource)
            : throw new IngestionException("HTTP 404.");
    }
}

/// <summary>In-memory knowledge store for one source.</summary>
internal sealed class FakeStore(SourceRecord? source) : IKnowledgeStore
{
    public Dictionary<string, NewChunk> Chunks { get; } = new(StringComparer.Ordinal);

    public string Status { get; private set; } = source is null ? "missing" : "pending";

    public string? LastError { get; private set; }

    public bool Deleted { get; set; }

    public Task<SourceRecord?> ClaimAsync(Guid tenantId, Guid sourceId, CancellationToken ct)
    {
        if (source is null || source.TenantId != tenantId || source.Id != sourceId || Status is not ("pending" or "ingesting"))
        {
            return Task.FromResult<SourceRecord?>(null);
        }

        Status = "ingesting";
        return Task.FromResult<SourceRecord?>(source);
    }

    public Task<IReadOnlySet<string>> ExistingHashesAsync(Guid tenantId, Guid sourceId, CancellationToken ct) =>
        Task.FromResult<IReadOnlySet<string>>(Chunks.Keys.ToHashSet(StringComparer.Ordinal));

    public Task<int?> ReplaceAsync(Guid tenantId, Guid sourceId, IReadOnlyCollection<string> keep, IReadOnlyList<NewChunk> added,
        CancellationToken ct)
    {
        if (Deleted)
        {
            return Task.FromResult<int?>(null);
        }

        foreach (var hash in Chunks.Keys.Where(h => !keep.Contains(h)).ToList())
        {
            Chunks.Remove(hash);
        }

        foreach (var chunk in added)
        {
            Chunks.TryAdd(chunk.Chunk.ContentHash, chunk);
        }

        Status = "ready";
        LastError = null;
        return Task.FromResult<int?>(Chunks.Count);
    }

    public Task FailAsync(Guid tenantId, Guid sourceId, string error, CancellationToken ct)
    {
        Status = "error";
        LastError = error;
        return Task.CompletedTask;
    }

    public Task<StuckOutcome> ResetStuckAsync(Guid tenantId, Guid sourceId, DateTimeOffset stuckBefore, int maxRetries,
        string error, CancellationToken ct) => throw new NotSupportedException("The job never sweeps.");

    public Task RestoreStuckAsync(Guid tenantId, Guid sourceId, DateTimeOffset stuckSince, CancellationToken ct) =>
        throw new NotSupportedException("The job never sweeps.");

    /// <summary>Lets the same source be ingested again (as Core.Api's ingest endpoint does).</summary>
    public void Requeue() => Status = "pending";
}
