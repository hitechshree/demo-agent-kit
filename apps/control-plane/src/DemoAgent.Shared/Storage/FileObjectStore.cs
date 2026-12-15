namespace DemoAgent.Core.Api.Services;

/// <summary>
/// Dev and test <see cref="IObjectStore"/> on the local disk (OBJECT_STORE_PATH). Keys are relative paths; any key
/// that would leave the root (absolute, <c>..</c>, drive letters) is rejected.
/// </summary>
public sealed class FileObjectStore(string root) : IObjectStore
{
    private readonly string _root = Path.GetFullPath(root);

    public async Task PutAsync(string key, Stream content, string contentType, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        var path = Resolve(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var file = File.Create(path);
        await using (file.ConfigureAwait(false))
        {
            await content.CopyToAsync(file, ct).ConfigureAwait(false);
        }
    }

    public Task<Stream?> GetAsync(string key, CancellationToken ct)
    {
        var path = Resolve(key);
        return Task.FromResult<Stream?>(File.Exists(path) ? File.OpenRead(path) : null);
    }

    public Task DeleteAsync(string key, CancellationToken ct)
    {
        File.Delete(Resolve(key));
        return Task.CompletedTask;
    }

    internal string Resolve(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var path = Path.GetFullPath(Path.Combine(_root, key));
        if (Path.IsPathRooted(key) || key.Contains("..", StringComparison.Ordinal)
            || !path.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new ArgumentException("Object key must be a relative path inside the store.", nameof(key));
        }

        return path;
    }
}
