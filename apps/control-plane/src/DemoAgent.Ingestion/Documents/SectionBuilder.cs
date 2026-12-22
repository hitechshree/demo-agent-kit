using System.Text;
using System.Text.RegularExpressions;

namespace DemoAgent.Ingestion.Documents;

/// <summary>
/// Collects paragraphs under a heading stack while a parser walks a document, and emits a section whenever the
/// heading changes. Whitespace is collapsed; empty paragraphs and sections are dropped. Stops taking text at
/// <see cref="MaxChars"/> so a huge document cannot exhaust memory.
/// </summary>
internal sealed partial class SectionBuilder(int maxChars = SectionBuilder.DefaultMaxChars)
{
    public const int DefaultMaxChars = 2_000_000;
    private readonly List<DocumentSection> _sections = [];
    private readonly List<string> _paragraphs = [];
    private readonly List<(int Level, string Text)> _headings = [];
    private int _chars;

    public int MaxChars => maxChars;

    public bool IsFull => _chars >= maxChars;

    /// <summary>Starts a new section under a heading of <paramref name="level"/> (1 = top).</summary>
    public void Heading(int level, string text)
    {
        var clean = Normalize(text);
        if (clean.Length == 0)
        {
            return;
        }

        Flush();
        _headings.RemoveAll(h => h.Level >= level);
        _headings.Add((level, clean.Length > 200 ? clean[..200] : clean));
    }

    /// <summary>Replaces the whole heading path (slides, PDF pages).</summary>
    public void Section(params string[] path)
    {
        Flush();
        _headings.Clear();
        for (var i = 0; i < path.Length; i++)
        {
            Heading(i + 1, path[i]);
        }
    }

    public void Paragraph(string text)
    {
        if (IsFull)
        {
            return;
        }

        var clean = Normalize(text);
        if (clean.Length == 0)
        {
            return;
        }

        if (_chars + clean.Length > maxChars)
        {
            clean = clean[..(maxChars - _chars)];
        }

        _chars += clean.Length;
        _paragraphs.Add(clean);
    }

    public IReadOnlyList<DocumentSection> Build()
    {
        Flush();
        return [.. _sections];
    }

    public static string Normalize(string text) => Whitespace().Replace(text ?? string.Empty, " ").Trim();

    private void Flush()
    {
        if (_paragraphs.Count == 0)
        {
            return;
        }

        var text = new StringBuilder().AppendJoin("\n\n", _paragraphs).ToString();
        _sections.Add(new DocumentSection([.. _headings.Select(h => h.Text)], text));
        _paragraphs.Clear();
    }

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();
}
