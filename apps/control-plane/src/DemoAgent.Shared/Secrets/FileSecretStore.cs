using System.Text.Json;
using System.Text.Json.Nodes;

namespace DemoAgent.Shared.Secrets;

/// <summary>
/// Dev-only <see cref="ISecretStore"/> over a JSON file (SECRET_STORE_PATH, gitignored), the same file the worker
/// reads. Values are plaintext, so Core.Api allows it only in local, dev and test; the file is written owner-only
/// (0600 on Unix) and replaced atomically. Cloud deployments use Key Vault or Secrets Manager adapters instead.
/// </summary>
public sealed class FileSecretStore(string path) : ISecretStore, IDisposable
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<IReadOnlyDictionary<string, string>?> GetAsync(string secretRef, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(secretRef);
        var root = await ReadAsync(ct).ConfigureAwait(false);
        return root[secretRef] is JsonObject entry
            ? entry.ToDictionary(p => p.Key, p => p.Value?.GetValue<string>() ?? string.Empty)
            : null;
    }

    public async Task SetAsync(string secretRef, IReadOnlyDictionary<string, string> value, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(secretRef);
        ArgumentNullException.ThrowIfNull(value);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var root = await ReadAsync(ct).ConfigureAwait(false);
            var entry = new JsonObject();
            foreach (var (key, item) in value)
            {
                entry[key] = item;
            }

            root[secretRef] = entry;
            var temp = path + ".tmp";
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            var stream = new FileStream(temp, options);
            await using (stream.ConfigureAwait(false))
            {
                await JsonSerializer.SerializeAsync(stream, root, Indented, ct).ConfigureAwait(false);
            }

            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    private async Task<JsonObject> ReadAsync(CancellationToken ct)
    {
        if (!File.Exists(path))
        {
            return [];
        }

        var text = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
        return JsonNode.Parse(text) as JsonObject ?? throw new InvalidDataException("Secret store file is not a JSON object.");
    }
}
