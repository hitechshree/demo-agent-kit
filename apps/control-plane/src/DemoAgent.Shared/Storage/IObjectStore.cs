namespace DemoAgent.Shared.Storage;

/// <summary>
/// Object storage (MinIO locally, S3 or Azure Blob in cloud), one instance per bucket. Refs are keys, never URLs.
/// Failures surface as <see cref="ObjectStoreException"/> (an <see cref="IOException"/>) with no credentials in the message.
/// </summary>
public interface IObjectStore
{
    Task PutAsync(string key, Stream content, string contentType, CancellationToken ct);

    /// <summary>The object's content, or null when the key does not exist. The caller disposes the stream.</summary>
    Task<Stream?> GetAsync(string key, CancellationToken ct);

    /// <summary>Deletes one object; a missing key is not an error (idempotent).</summary>
    Task DeleteAsync(string key, CancellationToken ct);

    /// <summary>
    /// Every object whose key starts with <paramref name="prefix"/> (a folder: non-empty, ending in <c>/</c>), in ordinal key
    /// order (S3's UTF-8 binary order for the ASCII keys of <see cref="ObjectKeys"/>).
    /// </summary>
    IAsyncEnumerable<StoredObject> ListAsync(string prefix, CancellationToken ct);

    /// <summary>
    /// Like <see cref="ListAsync(string, CancellationToken)"/> but only keys ordinally after <paramref name="startAfter"/> (all keys
    /// when null), so a bounded scan can resume where it stopped. The default filters a full listing; stores that can seek override it.
    /// </summary>
    async IAsyncEnumerable<StoredObject> ListAsync(string prefix, string? startAfter,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var item in ListAsync(prefix, ct).ConfigureAwait(false))
        {
            if (startAfter is null || string.CompareOrdinal(item.Key, startAfter) > 0)
            {
                yield return item;
            }
        }
    }

    /// <summary>Deletes every object under <paramref name="prefix"/> (see <see cref="ListAsync"/>); returns how many. Idempotent.</summary>
    Task<int> DeletePrefixAsync(string prefix, CancellationToken ct);
}
