using System.IO.Compression;
using DocumentFormat.OpenXml.Packaging;

namespace DemoAgent.Ingestion.Parsing;

/// <summary>
/// Limits for untrusted Office files (zip bombs, ADR 0017): the package is refused before it is opened when it has
/// too many entries or declares too much uncompressed data (.NET refuses entries that inflate beyond their declared
/// size), and each XML part is capped in characters.
/// </summary>
internal static class OpenXmlLimits
{
    public const long MaxCharactersInPart = 20_000_000;
    public const long MaxUncompressedBytes = 100L * 1024 * 1024;
    public const int MaxEntries = 2000;

    public static OpenSettings Settings => new() { MaxCharactersInPart = MaxCharactersInPart, AutoSave = false };

    public static void CheckPackage(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        using var zip = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
        if (zip.Entries.Count > MaxEntries || zip.Entries.Sum(e => e.Length) > MaxUncompressedBytes)
        {
            throw new IngestionException("The document expands to more data than is allowed.");
        }
    }
}
