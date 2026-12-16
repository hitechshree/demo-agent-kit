using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace DemoAgent.Ingestion.DocAi;

/// <summary>
/// Reads the Markdown out of a Sarvam parse result ZIP (<c>manifest.json</c>, <c>&lt;file&gt;/&lt;file&gt;.md</c>,
/// <c>metadata/page_NNN.json</c>). Untrusted archive (zip bombs, ADR 0017): refused before reading when it has more
/// than <see cref="MaxEntries"/> entries or declares more than <see cref="MaxUncompressedBytes"/>, and each read is
/// counted. Tables come back as HTML; tags are dropped and entities decoded so chunks hold plain text.
/// </summary>
internal static partial class DocAiOutput
{
    public const int MaxEntries = 500;
    public const long MaxUncompressedBytes = 50L * 1024 * 1024;

    public static string Markdown(byte[] archive)
    {
        ArgumentNullException.ThrowIfNull(archive);
        if (archive.Length < 2 || archive[0] != 'P' || archive[1] != 'K')
        {
            throw new DocAiException("Sarvam returned a result that is not a ZIP archive.");
        }

        try
        {
            using var zip = new ZipArchive(new MemoryStream(archive, writable: false), ZipArchiveMode.Read);
            if (zip.Entries.Count > MaxEntries || zip.Entries.Sum(e => e.Length) > MaxUncompressedBytes)
            {
                throw new DocAiException("Sarvam's result expands to more data than is allowed.");
            }

            var parts = zip.Entries
                .Where(e => e.FullName.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                    && !e.FullName.Contains("metadata/", StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.FullName, StringComparer.Ordinal)
                .Select(Read)
                .ToList();
            return parts.Count == 0
                ? throw new DocAiException("Sarvam's result holds no Markdown file.")
                : Clean(string.Join("\n\n", parts));
        }
        catch (InvalidDataException ex)
        {
            throw new DocAiException("Sarvam's result archive is damaged.", ex);
        }
    }

    /// <summary>Drops HTML tags (tables, line breaks) and decodes entities; Markdown structure is kept.</summary>
    public static string Clean(string markdown)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        var text = BlockTag().Replace(markdown, "\n");
        text = Tag().Replace(text, " ");
        return WebUtility.HtmlDecode(text);
    }

    private static string Read(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            if (buffer.Length + read > MaxUncompressedBytes)
            {
                throw new DocAiException("Sarvam's result expands to more data than is allowed.");
            }

            buffer.Write(chunk, 0, read);
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    [GeneratedRegex(@"</?(tr|p|div|br|table|h[1-6]|li)\b[^>]{0,200}>", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex BlockTag();

    [GeneratedRegex(@"</?[a-zA-Z][^>]{0,200}>", RegexOptions.CultureInvariant)]
    private static partial Regex Tag();
}
