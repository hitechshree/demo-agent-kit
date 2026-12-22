namespace DemoAgent.Ingestion.Parsing;

/// <summary>
/// Letters of a text by script (ADR 0037): how much is not Latin, and the Sarvam document language (BCP-47) of the
/// dominant script: Latin is <c>en-IN</c>, the Indian scripts map to their main language (Devanagari <c>hi-IN</c>,
/// Bengali <c>bn-IN</c>, ...), Arabic script to <c>ur-IN</c>; anything else has no code (Sarvam's Indic default).
/// </summary>
internal sealed record ScriptProfile(int Letters, int Latin, string? DominantLanguage)
{
    private static readonly (char From, char To, string Language)[] Scripts =
    [
        ('\u0900', '\u097F', "hi-IN"), ('\u0980', '\u09FF', "bn-IN"), ('\u0A00', '\u0A7F', "pa-IN"),
        ('\u0A80', '\u0AFF', "gu-IN"), ('\u0B00', '\u0B7F', "od-IN"), ('\u0B80', '\u0BFF', "ta-IN"),
        ('\u0C00', '\u0C7F', "te-IN"), ('\u0C80', '\u0CFF', "kn-IN"), ('\u0D00', '\u0D7F', "ml-IN"),
        ('\u0600', '\u06FF', "ur-IN"),
    ];

    public int NonLatin => Letters - Latin;

    /// <summary>Share of letters that are not Latin, 0..1 (0 for a text without letters).</summary>
    public double NonLatinShare => Letters == 0 ? 0 : (double)NonLatin / Letters;

    public static ScriptProfile Of(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var counts = new int[Scripts.Length];
        int letters = 0, latin = 0;
        foreach (var c in text)
        {
            var index = Array.FindIndex(Scripts, s => c >= s.From && c <= s.To);
            if (index >= 0)
            {
                // Indic vowel signs are marks, not letters; they still belong to the script.
                counts[index]++;
                letters++;
            }
            else if (char.IsLetter(c))
            {
                letters++;
                if (c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '\u00C0' and <= '\u024F'))
                {
                    latin++;
                }
            }
        }

        var top = counts.Select((count, i) => (count, i)).MaxBy(x => x.count);
        string? language = letters == 0 ? null
            : latin * 2 > letters ? "en-IN"
            : top.count * 2 > letters - latin ? Scripts[top.i].Language
            : null;
        return new ScriptProfile(letters, latin, language);
    }
}
