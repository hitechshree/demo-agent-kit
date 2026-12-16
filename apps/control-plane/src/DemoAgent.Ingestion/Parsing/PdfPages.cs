using UglyToad.PdfPig;
using UglyToad.PdfPig.Writer;

namespace DemoAgent.Ingestion.Parsing;

/// <summary>Page count of a PDF and cutting it into page batches (Sarvam parses at most 20 pages per job; ADR 0037).</summary>
internal static class PdfPages
{
    public static int Count(byte[] pdf)
    {
        try
        {
            using var document = PdfDocument.Open(pdf);
            return document.NumberOfPages;
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            throw new IngestionException("The pdf document could not be read.", ex);
        }
    }

    /// <summary>The whole file when it has at most <paramref name="pagesPerPart"/> pages, else one PDF per batch, in order.</summary>
    public static IReadOnlyList<byte[]> Split(byte[] pdf, int pagesPerPart)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pagesPerPart, 1);
        try
        {
            using var document = PdfDocument.Open(pdf);
            if (document.NumberOfPages <= pagesPerPart)
            {
                return [pdf];
            }

            var parts = new List<byte[]>();
            for (var first = 1; first <= document.NumberOfPages; first += pagesPerPart)
            {
                using var builder = new PdfDocumentBuilder();
                var last = Math.Min(first + pagesPerPart - 1, document.NumberOfPages);
                for (var page = first; page <= last; page++)
                {
                    builder.AddPage(document, page);
                }

                parts.Add(builder.Build());
            }

            return parts;
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException or IngestionException))
        {
            throw new IngestionException("The pdf document could not be split into page batches.", ex);
        }
    }
}
