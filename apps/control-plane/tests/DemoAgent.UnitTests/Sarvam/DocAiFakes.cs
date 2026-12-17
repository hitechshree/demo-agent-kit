extern alias ingestion;
using System.IO.Compression;
using System.Text;
using ingestion::DemoAgent.Ingestion.DocAi;

namespace DemoAgent.UnitTests.Sarvam;

/// <summary>Scripted Sarvam document parser (hard rule 11).</summary>
internal sealed class FakeDocAiClient : ISarvamDocAiClient
{
    public List<(int Bytes, string FileName, string? Language)> Calls { get; } = [];

    public Func<int, DocAiResult> Answer { get; set; } = i => new DocAiResult($"# Part {i + 1}\n\nनमस्ते, यह स्कैन किया गया पृष्ठ है।", 1);

    public Exception? Error { get; set; }

    public Task<DocAiResult> ParseAsync(byte[] file, string fileName, string? language, CancellationToken ct)
    {
        Calls.Add((file.Length, fileName, language));
        return Error is null ? Task.FromResult(Answer(Calls.Count - 1)) : Task.FromException<DocAiResult>(Error);
    }
}

/// <summary>In-memory page usage per tenant.</summary>
internal sealed class FakeUsageStore : IDocParseUsageStore
{
    public Dictionary<Guid, int> Pages { get; } = [];

    public Task<bool> TryReserveAsync(Guid tenantId, int pages, int cap, CancellationToken ct)
    {
        var used = Pages.GetValueOrDefault(tenantId);
        if (used + pages > cap)
        {
            return Task.FromResult(false);
        }

        Pages[tenantId] = used + pages;
        return Task.FromResult(true);
    }

    public Task AddAsync(Guid tenantId, int pages, CancellationToken ct)
    {
        Pages[tenantId] = Pages.GetValueOrDefault(tenantId) + pages;
        return Task.CompletedTask;
    }
}

internal static class ResultZips
{
    public static byte[] Build(params (string Name, string Content)[] entries)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open(), Encoding.UTF8);
                writer.Write(content);
            }
        }

        return stream.ToArray();
    }
}
