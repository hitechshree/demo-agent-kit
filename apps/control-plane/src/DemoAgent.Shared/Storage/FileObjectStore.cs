using System.Runtime.CompilerServices;

namespace DemoAgent.Shared.Storage;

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
        var path = Resolve(key);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<StoredObject> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken ct)
    {
        var folder = Resolve(ObjectKeys.RequirePrefix(prefix).TrimEnd('/'));
        if (!Directory.Exists(folder))
        {
            yield break;
        }

        // Sorted so the listing order matches S3 (IObjectStore.ListAsync); this store is for local development only.
        var keyed = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Select(path => (Path: path, Key: Path.GetRelativePath(_root, path).Replace(Path.DirectorySeparatorChar, '/')))
            .OrderBy(f => f.Key, StringComparer.Ordinal);
        foreach (var (path, key) in keyed)
        {
            ct.ThrowIfCancellationRequested();
            var info = new FileInfo(path);
            yield return new StoredObject(key, info.Length, new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero));
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    public Task<int> DeletePrefixAsync(string prefix, CancellationToken ct)
    {
        var folder = Resolve(ObjectKeys.RequirePrefix(prefix).TrimEnd('/'));
        if (!Directory.Exists(folder))
        {
            return Task.FromResult(0);
        }

        var count = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Count();
        Directory.Delete(folder, recursive: true);
        return Task.FromResult(count);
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
