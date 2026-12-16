extern alias ingestion;
using System.Text;
using ingestion::DemoAgent.Ingestion;
using ingestion::DemoAgent.Ingestion.Documents;
using ingestion::DemoAgent.Ingestion.Parsing;

namespace DemoAgent.UnitTests.Ingestion;

public sealed class ParserTests
{
    private static readonly Uri FileUri = new("tenant/t/knowledge/x", UriKind.Relative);

    [Fact]
    public void Markdown_sections_follow_headings_and_ignore_code_fences()
    {
        var doc = MarkdownDocumentParser.Parse(File.ReadAllText(SampleDocuments.DataPath("pricing.md")), "pricing.md", null);

        Assert.Equal("Acme Ledger pricing", doc.Title);
        Assert.Equal(
            [["Acme Ledger pricing"], ["Acme Ledger pricing", "Starter"], ["Acme Ledger pricing", "Enterprise"],
                ["Acme Ledger pricing", "Enterprise", "Support"]],
            doc.Sections.Select(s => s.HeadingPath.ToArray()).ToArray());
        var enterprise = doc.Sections[2].Text;
        Assert.Contains("SAML single sign-on", enterprise, StringComparison.Ordinal);
        Assert.Contains("# not a heading", enterprise, StringComparison.Ordinal);
    }

    [Fact]
    public void Markdown_keeps_link_text_and_drops_markers()
    {
        var doc = MarkdownDocumentParser.Parse("- See **the** [docs](https://x.test) and ![logo](a.png)\n", "a.md", "Given");

        Assert.Equal("Given", doc.Title);
        Assert.Equal("See the docs and logo", Assert.Single(doc.Sections).Text);
    }

    [Fact]
    public void Text_is_one_section_of_paragraphs()
    {
        var doc = TextDocumentParser.Parse(File.ReadAllText(SampleDocuments.DataPath("faq.txt")), "faq.txt", "FAQ");

        var section = Assert.Single(doc.Sections);
        Assert.Empty(section.HeadingPath);
        Assert.Equal(4, section.Text.Split("\n\n").Length);
    }

    [Fact]
    public void Html_reads_main_content_headings_and_links_but_not_boilerplate()
    {
        var page = HtmlDocumentParser.Parse(File.ReadAllText(SampleDocuments.DataPath("site", "index.html")),
            new Uri("http://site.test/index.html"));

        Assert.Equal("Acme Ledger", page.Document.Title);
        var text = string.Join("\n", page.Document.Sections.Select(s => s.Text));
        Assert.Contains("Invoices with reminders", text, StringComparison.Ordinal);
        Assert.DoesNotContain("tracking", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Copyright", text, StringComparison.Ordinal);
        Assert.Equal(["Acme Ledger", "Features"], page.Document.Sections[1].HeadingPath);
        Assert.Contains(new Uri("http://site.test/pricing.html"), page.Links);
        Assert.Contains(new Uri("http://site.test/security.html"), page.Links);
        Assert.Contains(new Uri("https://elsewhere.example/page"), page.Links);
        Assert.DoesNotContain(page.Links, l => l.Fragment.Length > 0);
    }

    [Fact]
    public void Html_without_title_uses_first_h1_and_reads_body()
    {
        var page = HtmlDocumentParser.Parse("<body><h1>Only</h1><div>Some <b>bold</b> text</div><a href=\"mailto:a@b.c\">m</a></body>",
            new Uri("http://site.test/"));

        Assert.Equal("Only", page.Document.Title);
        Assert.Equal("Some bold text\n\nm", Assert.Single(page.Document.Sections).Text);
        Assert.Empty(page.Links);
    }

    [Fact]
    public void Pdf_has_one_section_per_page()
    {
        var bytes = SampleDocuments.Pdf("Invoices are emailed every month.", "Refunds take five days.");

        var doc = DocumentParser.Parse(DocumentKind.Pdf, bytes, FileUri, "Billing guide", default);

        Assert.Equal("Billing guide", doc.Title);
        Assert.Equal([["Page 1"], ["Page 2"]], doc.Sections.Select(s => s.HeadingPath.ToArray()).ToArray());
        Assert.Contains("Refunds take five days.", doc.Sections[1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Docx_uses_title_and_heading_styles()
    {
        var bytes = SampleDocuments.Docx(("Title", "Acme handbook"), ("Heading1", "Billing"), (null, "Invoices go out monthly."),
            ("Heading2", "Refunds"), (null, "Refunds take five days."), ("Heading1", "Security"), (null, "Data is encrypted."));

        var doc = DocumentParser.Parse(DocumentKind.Docx, bytes, FileUri, "file name", default);

        Assert.Equal("Acme handbook", doc.Title);
        Assert.Equal([["Billing"], ["Billing", "Refunds"], ["Security"]], doc.Sections.Select(s => s.HeadingPath.ToArray()).ToArray());
    }

    [Fact]
    public void Pptx_has_one_section_per_slide_headed_by_its_title()
    {
        var bytes = SampleDocuments.Pptx(("Roadmap", "Mobile app is planned."), (null, "Questions welcome."));

        var doc = DocumentParser.Parse(DocumentKind.Pptx, bytes, FileUri, "deck", default);

        Assert.Equal("deck", doc.Title);
        Assert.Equal([["Roadmap"], ["Slide 2"]], doc.Sections.Select(s => s.HeadingPath.ToArray()).ToArray());
        Assert.Equal("Mobile app is planned.", doc.Sections[0].Text);
    }

    [Theory]
    [InlineData(DocumentKind.Pdf)]
    [InlineData(DocumentKind.Docx)]
    [InlineData(DocumentKind.Pptx)]
    [InlineData(DocumentKind.Unknown)]
    public void Broken_or_unknown_files_raise_a_safe_ingestion_error(DocumentKind kind)
    {
        var error = Assert.Throws<IngestionException>(() =>
            DocumentParser.Parse(kind, Encoding.UTF8.GetBytes("not a real file"), FileUri, null, default));

        Assert.DoesNotContain("tenant/", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("a/b.PDF", DocumentKind.Pdf)]
    [InlineData("b.docx", DocumentKind.Docx)]
    [InlineData("c.pptx", DocumentKind.Pptx)]
    [InlineData("d.markdown", DocumentKind.Markdown)]
    [InlineData("e.txt", DocumentKind.Text)]
    [InlineData("f.htm", DocumentKind.Html)]
    [InlineData("g.exe", DocumentKind.Unknown)]
    public void Kinds_come_from_extensions(string path, DocumentKind expected) =>
        Assert.Equal(expected, DocumentKinds.FromExtension(path));

    [Theory]
    [InlineData("text/html", DocumentKind.Html)]
    [InlineData("application/xhtml+xml", DocumentKind.Html)]
    [InlineData("application/pdf", DocumentKind.Pdf)]
    [InlineData("application/vnd.openxmlformats-officedocument.wordprocessingml.document", DocumentKind.Docx)]
    [InlineData("application/vnd.openxmlformats-officedocument.presentationml.presentation", DocumentKind.Pptx)]
    [InlineData("text/markdown", DocumentKind.Markdown)]
    [InlineData("text/plain", DocumentKind.Text)]
    [InlineData("image/png", DocumentKind.Unknown)]
    [InlineData(null, DocumentKind.Unknown)]
    public void Kinds_come_from_media_types(string? mediaType, DocumentKind expected) =>
        Assert.Equal(expected, DocumentKinds.FromMediaType(mediaType));

    [Fact]
    public void Section_builder_caps_text_and_trims_long_headings()
    {
        var builder = new SectionBuilder(maxChars: 10);
        builder.Heading(1, new string('h', 300));
        builder.Paragraph("0123456789abc");
        builder.Paragraph("more");

        var section = Assert.Single(builder.Build());
        Assert.True(builder.IsFull);
        Assert.Equal("0123456789", section.Text);
        Assert.Equal(200, section.HeadingPath[0].Length);
    }

    [Fact]
    public void Decode_reads_utf8_with_bom()
    {
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("नमस्ते")).ToArray();
        Assert.Equal("नमस्ते", DocumentParser.Decode(bytes));
    }

    [Fact]
    public void Parsed_document_records_carry_their_values()
    {
        var doc = new ParsedDocument("u", "t", [new DocumentSection(["h"], "x")]);
        Assert.Equal("x", doc.Sections[0].Text);
    }

    [Fact]
    public void Deeply_nested_html_is_cut_off_instead_of_overflowing_the_stack()
    {
        var depth = HtmlDocumentParser.MaxDepth * 20;
        var html = "<body>" + string.Concat(Enumerable.Repeat("<div>", depth)) + "deep" + "<p>top</p>";

        var page = HtmlDocumentParser.Parse(html, new Uri("http://site.test/"));

        Assert.DoesNotContain("deep", string.Concat(page.Document.Sections.Select(s => s.Text)), StringComparison.Ordinal);
    }

    [Fact]
    public void Office_packages_with_too_many_entries_are_refused_before_parsing()
    {
        using var buffer = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(buffer, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            for (var i = 0; i <= 2000; i++)
            {
                zip.CreateEntry($"x/{i}.xml");
            }
        }

        var error = Assert.Throws<IngestionException>(() =>
            DocumentParser.Parse(DocumentKind.Docx, buffer.ToArray(), FileUri, "bomb", default));
        Assert.Equal("The document expands to more data than is allowed.", error.Message);
    }
}
