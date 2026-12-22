using System.Text;
using DemoAgent.Ingestion.DocAi;
using DemoAgent.Ingestion.Documents;

namespace DemoAgent.Ingestion.Parsing;

/// <summary>
/// DOC_PARSER_PROVIDER=sarvam (ADR 0037). Images always go to Sarvam. A PDF is first read locally and goes to Sarvam
/// only when that text looks like a scan (fewer than DOC_PARSER_MIN_CHARS_PER_PAGE characters per page) or is mostly
/// non-Latin (at least DOC_PARSER_NON_LATIN_PERCENT, where PDF font encodings often garble Indic text). Every other
/// format stays local. Sarvam is skipped, keeping the local text when there is any, when the file has more than
/// SARVAM_DOC_MAX_PAGES_PER_FILE pages, the tenant's SARVAM_DOC_MONTHLY_PAGE_CAP would be passed, or Sarvam fails.
/// Long PDFs are sent in batches of 20 pages; Sarvam's Markdown feeds the usual Markdown parser and chunker.
/// </summary>
internal sealed partial class RoutingDocumentParser(LocalDocumentParser local, ISarvamDocAiClient sarvam,
    IDocParseUsageStore usage, DocParserOptions options, ILogger<RoutingDocumentParser> logger) : IDocumentParser
{
    public async Task<ParsedDocument> ParseAsync(DocumentInput input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.Kind == DocumentKind.Image)
        {
            return await ReadWithSarvamAsync(input, pages: 1, fallback: null, options.Language, "image", ct).ConfigureAwait(false);
        }

        if (input.Kind != DocumentKind.Pdf)
        {
            return await local.ParseAsync(input, ct).ConfigureAwait(false);
        }

        var pages = PdfPages.Count(input.Bytes);
        var document = await local.ParseAsync(input, ct).ConfigureAwait(false);
        var text = string.Join("\n", document.Sections.Select(s => s.Text));
        var profile = ScriptProfile.Of(text);
        var reason = Reason(text.Length, pages, profile);
        if (reason is null)
        {
            return document;
        }

        var language = string.IsNullOrWhiteSpace(options.Language) ? profile.DominantLanguage : options.Language;
        return await ReadWithSarvamAsync(input, pages, document, language, reason, ct).ConfigureAwait(false);
    }

    /// <summary>Why a PDF needs Sarvam, or null when the local text is good enough.</summary>
    internal string? Reason(int characters, int pages, ScriptProfile profile)
    {
        if (characters < (long)options.MinCharsPerPage * Math.Max(pages, 1))
        {
            return "little text (scan)";
        }

        return profile.NonLatinShare * 100 >= options.NonLatinPercent ? "non-Latin script" : null;
    }

    private async Task<ParsedDocument> ReadWithSarvamAsync(DocumentInput input, int pages, ParsedDocument? fallback,
        string? language, string reason, CancellationToken ct)
    {
        if (pages > options.MaxPagesPerFile)
        {
            return Fallback(input, fallback, $"it has more than {options.MaxPagesPerFile} pages");
        }

        if (!await usage.TryReserveAsync(input.TenantId, pages, options.MonthlyPageCap, ct).ConfigureAwait(false))
        {
            return Fallback(input, fallback, "the monthly page limit for document reading is reached");
        }

        LogSending(input.TenantId, pages, reason);
        var markdown = new StringBuilder();
        var billed = 0;
        try
        {
            var parts = input.Kind == DocumentKind.Pdf
                ? await Task.Run(() => PdfPages.Split(input.Bytes, SarvamDocAiClient.MaxPagesPerJob), ct).ConfigureAwait(false)
                : [input.Bytes];
            foreach (var part in parts)
            {
                var result = await sarvam.ParseAsync(part, input.FileName, language, ct).ConfigureAwait(false);
                billed += result.Pages;
                markdown.Append(result.Markdown).Append("\n\n");
            }
        }
        catch (DocAiException ex)
        {
            return Fallback(input, fallback, ex.Message);
        }
        finally
        {
            if (billed > pages)
            {
                await usage.AddAsync(input.TenantId, billed - pages, CancellationToken.None).ConfigureAwait(false);
            }
        }

        var parsed = MarkdownDocumentParser.Parse(markdown.ToString(), input.Uri, input.Title);
        return parsed.Sections.Count > 0 ? parsed : Fallback(input, fallback, "Sarvam found no text");
    }

    /// <summary>The local text when there is some, else a safe error for the source's last_error.</summary>
    private ParsedDocument Fallback(DocumentInput input, ParsedDocument? local, string why)
    {
        LogSkipped(input.TenantId, why);
        return local is { Sections.Count: > 0 }
            ? local
            : throw new IngestionException("The document has no readable text and Sarvam could not read it: " + why + ".");
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Tenant {TenantId}: sending {Pages} pages to Sarvam ({Reason})")]
    private partial void LogSending(Guid tenantId, int pages, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tenant {TenantId}: Sarvam document reading skipped: {Why}")]
    private partial void LogSkipped(Guid tenantId, string why);
}
