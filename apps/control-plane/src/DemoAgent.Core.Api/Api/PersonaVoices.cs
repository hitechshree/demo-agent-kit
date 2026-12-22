using System.Text.Json;
using System.Text.RegularExpressions;

namespace DemoAgent.Core.Api.Api;

/// <summary>
/// Per-language TTS voices in <c>personas.voice.voices</c> (ADR 0039): <c>{"hi": "hi_IN-pratham-medium"}</c>.
/// Keys are persona languages; values are voice ids without path separators (the worker uses them as model
/// file names). Same rule as the worker's <c>i18n/voices.py</c>.
/// </summary>
internal static partial class PersonaVoices
{
    public const string VoicesProperty = "voices";

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_.:-]{0,99}$")]
    private static partial Regex VoiceIdRegex();

    [GeneratedRegex(Validation.LanguagePattern)]
    private static partial Regex LanguageRegex();

    public static bool IsSafeVoiceId(string? value) =>
        value is not null && VoiceIdRegex().IsMatch(value) && !value.Contains("..", StringComparison.Ordinal);

    /// <summary>True when <paramref name="voice"/> has no <c>voices</c> or a valid one for <paramref name="languages"/>.</summary>
    public static bool AreValid(JsonElement voice, IReadOnlyCollection<string>? languages)
    {
        if (voice.ValueKind != JsonValueKind.Object || !voice.TryGetProperty(VoicesProperty, out var voices)
            || voices.ValueKind == JsonValueKind.Null)
        {
            return true;
        }
        if (voices.ValueKind != JsonValueKind.Object)
        {
            return false;
        }
        foreach (var entry in voices.EnumerateObject())
        {
            if (!LanguageRegex().IsMatch(entry.Name) || entry.Value.ValueKind != JsonValueKind.String
                || !IsSafeVoiceId(entry.Value.GetString()))
            {
                return false;
            }
            if (languages is { Count: > 0 } && !languages.Contains(entry.Name))
            {
                return false;
            }
        }
        return true;
    }
}
