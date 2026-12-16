using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace DemoAgent.Shared.Storage;

/// <summary>
/// In-memory fake <see cref="IObjectStore"/> for tests (hard rule 11). <see cref="FailOn"/> makes every call whose key
/// or prefix contains the text throw <see cref="ObjectStoreException"/>, to test retry paths.
/// </summary>
public sealed class InMemoryObjectStore(TimeProvider? clock = null) : IObjectStore
{
    private readonly ConcurrentDictionary<string, (byte[] Data, DateTimeOffset Modified)> _objects = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public string? FailOn { get; set; }

    public IReadOnlyCollection<string> Keys => [.. _objects.Keys.Order(StringComparer.Ordinal)];

    public async Task PutAsync(string key, Stream content, string contentType, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        Check(ObjectKeys.RequireKey(key));
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, ct).ConfigureAwait(false);
        _objects[key] = (buffer.ToArray(), _clock.GetUtcNow());
    }

    /// <summary>Adds an object with a given modification time (tests of age-based sweeps).</summary>
    public void Seed(string key, DateTimeOffset modified, byte[]? data = null) =>
        _objects[ObjectKeys.RequireKey(key)] = (data ?? [], modified);

    public Task<Stream?> GetAsync(string key, CancellationToken ct)
    {
        Check(ObjectKeys.RequireKey(key));
        return Task.FromResult<Stream?>(_objects.TryGetValue(key, out var o) ? new MemoryStream(o.Data, writable: false) : null);
    }

    public Task DeleteAsync(string key, CancellationToken ct)
    {
        Check(ObjectKeys.RequireKey(key));
        _objects.TryRemove(key, out _);
        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<StoredObject> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken ct)
    {
        Check(ObjectKeys.RequirePrefix(prefix));
        foreach (var (key, value) in _objects.Where(o => o.Key.StartsWith(prefix, StringComparison.Ordinal))
                     .OrderBy(o => o.Key, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            yield return new StoredObject(key, value.Data.Length, value.Modified);
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    public Task<int> DeletePrefixAsync(string prefix, CancellationToken ct)
    {
        Check(ObjectKeys.RequirePrefix(prefix));
        var count = _objects.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).Count(k => _objects.TryRemove(k, out _));
        return Task.FromResult(count);
    }

    private void Check(string keyOrPrefix)
    {
        if (FailOn is { Length: > 0 } text && keyOrPrefix.Contains(text, StringComparison.Ordinal))
        {
            throw new ObjectStoreException("Object store call failed (fake).");
        }
    }
}
