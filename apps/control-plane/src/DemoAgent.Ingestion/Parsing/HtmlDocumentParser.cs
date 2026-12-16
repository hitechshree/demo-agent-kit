using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using DemoAgent.Ingestion.Documents;

namespace DemoAgent.Ingestion.Parsing;

/// <summary>
/// HTML to headed sections with AngleSharp (no scripts run). Reads <c>main</c> (or <c>article</c>, else <c>body</c>),
/// drops scripts, styles, forms, navigation, headers, footers and asides, starts a section at each h1-h6 and a new
/// paragraph at each block element.
/// </summary>
internal static class HtmlDocumentParser
{
    private static readonly HashSet<string> Skipped = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "noscript", "template", "svg", "canvas", "iframe", "nav", "header", "footer", "aside", "form",
        "button", "select", "textarea", "dialog",
    };

    private static readonly HashSet<string> Blocks = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "div", "section", "article", "main", "li", "ul", "ol", "dl", "dt", "dd", "table", "tr", "td", "th", "pre",
        "blockquote", "figure", "figcaption", "caption", "br", "hr", "details", "summary",
    };

    public static HtmlPage Parse(string html, Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        var document = new HtmlParser().ParseDocument(html ?? string.Empty);
        var root = (IElement?)document.QuerySelector("main") ?? document.QuerySelector("article") ?? document.Body;
        var builder = new SectionBuilder();
        var paragraph = new List<string>();
        if (root is not null)
        {
            Walk(root, builder, paragraph, 0);
        }

        builder.Paragraph(string.Join(' ', paragraph));
        var title = SectionBuilder.Normalize(document.Title ?? string.Empty);
        if (title.Length == 0)
        {
            title = SectionBuilder.Normalize(document.QuerySelector("h1")?.TextContent ?? string.Empty);
        }

        return new HtmlPage(
            new ParsedDocument(uri.AbsoluteUri, title.Length == 0 ? null : title, builder.Build()), Links(document, uri));
    }

    /// <summary>Elements nested deeper than this are skipped, so hostile nesting cannot overflow the stack.</summary>
    public const int MaxDepth = 256;

    private static void Walk(INode node, SectionBuilder builder, List<string> paragraph, int depth)
    {
        if (depth > MaxDepth)
        {
            return;
        }

        foreach (var child in node.ChildNodes)
        {
            if (builder.IsFull)
            {
                return;
            }

            if (child.NodeType == NodeType.Text)
            {
                paragraph.Add(child.TextContent);
                continue;
            }

            if (child is not IElement element || Skipped.Contains(element.LocalName) || element.HasAttribute("hidden"))
            {
                continue;
            }

            var name = element.LocalName;
            if (name.Length == 2 && name[0] is 'h' or 'H' && name[1] is >= '1' and <= '6')
            {
                Flush(builder, paragraph);
                builder.Heading(name[1] - '0', element.TextContent);
                continue;
            }

            var block = Blocks.Contains(name);
            if (block)
            {
                Flush(builder, paragraph);
            }

            Walk(element, builder, paragraph, depth + 1);
            if (block)
            {
                Flush(builder, paragraph);
            }
        }
    }

    private static void Flush(SectionBuilder builder, List<string> paragraph)
    {
        builder.Paragraph(string.Join(' ', paragraph));
        paragraph.Clear();
    }

    private static List<Uri> Links(IDocument document, Uri page)
    {
        var links = new List<Uri>();
        foreach (var anchor in document.QuerySelectorAll("a[href]"))
        {
            var href = anchor.GetAttribute("href");
            if (string.IsNullOrWhiteSpace(href) || !Uri.TryCreate(page, href.Trim(), out var target)
                || (target.Scheme != Uri.UriSchemeHttp && target.Scheme != Uri.UriSchemeHttps))
            {
                continue;
            }

            links.Add(new UriBuilder(target) { Fragment = string.Empty }.Uri);
        }

        return links;
    }
}
