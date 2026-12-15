namespace DemoAgent.Core.Api.Services;

/// <summary>Object storage (MinIO locally, S3 or Azure Blob in cloud). Refs are keys, never URLs.</summary>
public interface IObjectStore
{
    Task PutAsync(string key, Stream content, string contentType, CancellationToken ct);

    Task<Stream?> GetAsync(string key, CancellationToken ct);

    Task DeleteAsync(string key, CancellationToken ct);
}
