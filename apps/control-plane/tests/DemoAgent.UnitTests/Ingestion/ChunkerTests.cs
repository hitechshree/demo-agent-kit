extern alias ingestion;
using ingestion::DemoAgent.Ingestion.Chunking;
using ingestion::DemoAgent.Ingestion.Documents;
using ingestion::DemoAgent.Ingestion.Parsing;

namespace DemoAgent.UnitTests.Ingestion;

public sealed class ChunkerTests
{
    private static string Sentences(int count, string word = "ledger") =>
        string.Join(' ', Enumerable.Range(0, count).Select(i => $"Sentence {i} talks about the {word} product features."));

    [Fact]
    public void Chunks_never_cross_headings_and_carry_their_path()
    {
        var doc = MarkdownDocumentParser.Parse(File.ReadAllText(SampleDocuments.DataPath("pricing.md")), "pricing.md", null);

        var chunks = new Chunker().Chunk(doc).ToList();

        Assert.Equal(doc.Sections.Count, chunks.Count);
        Assert.All(chunks.Zip(doc.Sections), p => Assert.Equal(p.Second.HeadingPath, p.First.HeadingPath));
        Assert.All(chunks, c => Assert.Equal("pricing.md", c.DocUri));
        Assert.All(chunks, c => Assert.Equal("en", c.Language));
        Assert.Equal("Acme Ledger pricing > Acme Ledger pricing > Enterprise\n" + chunks[2].Text, chunks[2].EmbeddingInput());
    }

    [Fact]
    public void Long_sections_split_near_the_target_with_overlap()
    {
        var chunker = new Chunker();
        var text = Sentences(200);

        var parts = chunker.Split(text).ToList();

        Assert.True(parts.Count >= 3);
        Assert.All(parts, p => Assert.InRange(TokenEstimator.Count(p), 1, Chunker.DefaultTarget + Chunker.DefaultOverlap));
        for (var i = 1; i < parts.Count; i++)
        {
            var previousTail = string.Join(' ', parts[i - 1].Split(' ').TakeLast(5));
            Assert.Contains(previousTail, parts[i], StringComparison.Ordinal);
        }

        var allWords = text.Split(' ');
        Assert.EndsWith(string.Join(' ', allWords.TakeLast(5)), parts[^1], StringComparison.Ordinal);
    }

    [Fact]
    public void A_sentence_longer_than_the_target_is_cut_into_word_windows()
    {
        var chunker = new Chunker(targetTokens: 20, overlapTokens: 5);
        var sentence = string.Join(' ', Enumerable.Repeat("word", 100));

        var parts = chunker.Split(sentence).ToList();

        Assert.True(parts.Count > 4);
        Assert.All(parts, p => Assert.InRange(TokenEstimator.Count(p), 1, 20));
    }

    [Fact]
    public void Paragraph_breaks_are_kept_inside_a_chunk()
    {
        var parts = new Chunker().Split("First paragraph.\n\nSecond paragraph.").ToList();

        Assert.Equal("First paragraph.\n\nSecond paragraph.", Assert.Single(parts));
    }

    [Fact]
    public void No_overlap_and_empty_text_are_supported()
    {
        var chunker = new Chunker(targetTokens: 30, overlapTokens: 0);
        Assert.Empty(chunker.Split("   "));
        var text = Sentences(20);
        var parts = chunker.Split(text).ToList();
        Assert.True(parts.Count > 1);
        Assert.Equal(text, string.Join(' ', parts));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(10, 10)]
    [InlineData(10, -1)]
    public void Invalid_sizes_are_rejected(int target, int overlap) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new Chunker(target, overlap));

    [Fact]
    public void Hash_is_sha256_of_the_text()
    {
        Assert.Equal("2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824", Chunker.Hash("hello"));
    }

    [Fact]
    public void Hindi_text_is_tagged_hi()
    {
        var doc = MarkdownDocumentParser.Parse(File.ReadAllText(SampleDocuments.DataPath("hindi.md")), "hindi.md", null);

        var chunks = new Chunker().Chunk(doc).ToList();

        Assert.All(chunks, c => Assert.Equal("hi", c.Language));
    }

    [Theory]
    [InlineData("short", null)]
    [InlineData("Invoices are emailed every month to customers.", "en")]
    [InlineData("Это русский текст о продукте и ценах.", null)]
    public void Language_tags_by_script(string text, string? expected) => Assert.Equal(expected, LanguageTagger.Tag(text));

    [Theory]
    [InlineData("", 0)]
    [InlineData("a", 1)]
    [InlineData("abcd efghi", 3)]
    public void Tokens_are_estimated_per_four_characters(string text, int expected) =>
        Assert.Equal(expected, TokenEstimator.Count(text));

    [Fact]
    public void Chunk_without_title_or_headings_embeds_its_text_only()
    {
        var chunk = new Chunker().Chunk(new ParsedDocument("u", null, [new DocumentSection([], "Plain text here.")])).Single();
        Assert.Equal("Plain text here.", chunk.EmbeddingInput());
        Assert.Equal(5, chunk.TokenCount); // Plain(2) text(1) here.(2)
    }
}
