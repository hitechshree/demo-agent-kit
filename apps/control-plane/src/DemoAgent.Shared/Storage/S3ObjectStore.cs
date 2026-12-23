using System.Net;
using System.Runtime.CompilerServices;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace DemoAgent.Shared.Storage;

/// <summary>
/// <see cref="IObjectStore"/> on one bucket of S3 or an S3-compatible store (MinIO: path-style addressing), through the
/// AWS SDK (ADR 0042). SDK and transport errors become <see cref="ObjectStoreException"/> carrying the operation, HTTP
/// status and S3 error code only: no keys, endpoints or credentials (hard rule 12).
/// </summary>
public sealed class S3ObjectStore(IAmazonS3 client, string bucket) : IObjectStore
{
    /// <summary>S3 lists and multi-deletes at most 1000 keys per request.</summary>
    public const int PageSize = 1000;

    public string Bucket { get; } = bucket;

    public async Task PutAsync(string key, Stream content, string contentType, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        var request = new PutObjectRequest
        {
            BucketName = Bucket, Key = ObjectKeys.RequireKey(key), InputStream = content, ContentType = contentType,
            AutoCloseStream = false,
        };
        await CallAsync("put", () => client.PutObjectAsync(request, ct), ct).ConfigureAwait(false);
    }

    public async Task<Stream?> GetAsync(string key, CancellationToken ct)
    {
        ObjectKeys.RequireKey(key);
        try
        {
            var response = await CallAsync("get", () => client.GetObjectAsync(Bucket, key, ct), ct).ConfigureAwait(false);
            return response.ResponseStream;
        }
        catch (ObjectStoreException ex) when (ex.InnerException is AmazonS3Exception { StatusCode: HttpStatusCode.NotFound })
        {
            return null;
        }
    }

    public async Task DeleteAsync(string key, CancellationToken ct)
    {
        ObjectKeys.RequireKey(key);
        // S3 answers 204 for a missing key too, so this is idempotent.
        await CallAsync("delete", () => client.DeleteObjectAsync(Bucket, key, ct), ct).ConfigureAwait(false);
    }

    public IAsyncEnumerable<StoredObject> ListAsync(string prefix, CancellationToken ct) => ListAsync(prefix, null, ct);

    public async IAsyncEnumerable<StoredObject> ListAsync(string prefix, string? startAfter, [EnumeratorCancellation] CancellationToken ct)
    {
        var request = new ListObjectsV2Request { BucketName = Bucket, Prefix = ObjectKeys.RequirePrefix(prefix), MaxKeys = PageSize };
        if (startAfter is not null)
        {
            request.StartAfter = startAfter;
        }

        while (true)
        {
            var page = await CallAsync("list", () => client.ListObjectsV2Async(request, ct), ct).ConfigureAwait(false);
            foreach (var item in page.S3Objects ?? [])
            {
                var modified = item.LastModified is { } m ? new DateTimeOffset(m.ToUniversalTime(), TimeSpan.Zero) : DateTimeOffset.MinValue;
                yield return new StoredObject(item.Key, item.Size ?? 0, modified);
            }

            if (page.IsTruncated != true || string.IsNullOrEmpty(page.NextContinuationToken))
            {
                yield break;
            }

            request.ContinuationToken = page.NextContinuationToken;
        }
    }

    public async Task<int> DeletePrefixAsync(string prefix, CancellationToken ct)
    {
        ObjectKeys.RequirePrefix(prefix);
        // List first, then delete: deleting while paging would shift the listing under the continuation token.
        var keys = new List<KeyVersion>();
        await foreach (var item in ListAsync(prefix, ct).ConfigureAwait(false))
        {
            keys.Add(new KeyVersion { Key = item.Key });
        }

        foreach (var batch in keys.Chunk(PageSize))
        {
            await DeleteBatchAsync([.. batch], ct).ConfigureAwait(false);
        }

        return keys.Count;
    }

    private async Task DeleteBatchAsync(List<KeyVersion> keys, CancellationToken ct)
    {
        var request = new DeleteObjectsRequest { BucketName = Bucket, Objects = keys, Quiet = true };
        await CallAsync("delete-batch", async () =>
        {
            try
            {
                return await client.DeleteObjectsAsync(request, ct).ConfigureAwait(false);
            }
            catch (DeleteObjectsException ex)
            {
                // Some keys failed (the SDK raises this instead of returning DeleteErrors): report codes, never keys.
                var errors = ex.Response?.DeleteErrors ?? [];
                throw new ObjectStoreException(
                    $"Object store delete-batch failed for {errors.Count} of {keys.Count} objects ({errors.FirstOrDefault()?.Code}).", ex);
            }
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs one SDK call and turns every store-side failure into <see cref="ObjectStoreException"/>, so callers' storage-unavailable
    /// handling (503 with Retry-After, retention retry) sees one exception type: service errors (incl. <see cref="AmazonS3Exception"/>),
    /// client errors (credential resolution, signing), transport errors and timeouts. Cancellation by <paramref name="ct"/> and
    /// argument errors (programming errors) pass through unchanged.
    /// </summary>
    private static async Task<T> CallAsync<T>(string operation, Func<Task<T>> call, CancellationToken ct)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (Exception ex) when (IsStoreFailure(ex, ct))
        {
            throw Wrap(operation, ex);
        }
    }

    internal static bool IsStoreFailure(Exception ex, CancellationToken ct) => ex switch
    {
        ObjectStoreException => false,
        AmazonServiceException or AmazonClientException or HttpRequestException or IOException or TimeoutException
            or System.Net.Sockets.SocketException => true,
        // An HTTP timeout surfaces as TaskCanceledException without the caller having cancelled.
        OperationCanceledException => !ct.IsCancellationRequested,
        _ => false,
    };

    private static ObjectStoreException Wrap(string operation, Exception ex) => ex is AmazonServiceException service
        ? new ObjectStoreException($"Object store {operation} failed: HTTP {(int)service.StatusCode} {service.ErrorCode}.", ex)
        : new ObjectStoreException($"Object store {operation} failed: {ex.GetType().Name}.", ex);
}
