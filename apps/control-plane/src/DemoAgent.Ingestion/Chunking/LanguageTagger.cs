namespace DemoAgent.Ingestion.Chunking;

/// <summary>
/// Language tag of a chunk by script (ADR 0017): mostly Devanagari is <c>hi</c>, mostly Latin is <c>en</c>, anything
/// else (or under <see cref="MinLetters"/> letters) is untagged. Matches the supported voice languages (en, hi).
/// </summary>
internal static class LanguageTagger
{
    public const int MinLetters = 12;

    public static string? Tag(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        int devanagari = 0, latin = 0, letters = 0;
        foreach (var c in text)
        {
            if (c is >= 'ऀ' and <= 'ॿ')
            {
                devanagari++;
                letters++;
            }
            else if (char.IsLetter(c))
            {
                letters++;
                if (c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= 'À' and <= 'ɏ'))
                {
                    latin++;
                }
            }
        }

        if (letters < MinLetters)
        {
            return null;
        }

        if (devanagari * 10 >= letters * 3)
        {
            return "hi";
        }

        return latin * 10 >= letters * 6 ? "en" : null;
    }
}
