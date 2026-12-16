using System.Text.RegularExpressions;

namespace DemoAgent.Shared.Security;

/// <summary>
/// Masks personal data for logs, events and briefs (hard rule 12): emails as <c>j***@acme.com</c>, phone numbers with
/// all but the last two digits replaced. Free text also covers the spoken forms speech-to-text produces
/// ("jane at acme dot com", "nine eight seven six ...", "double five"), ADR 0046.
/// </summary>
public static partial class PiiMask
{
    /// <summary><c>jane@acme.com</c> -> <c>j***@acme.com</c>; anything that is not an email becomes <c>***</c>.</summary>
    public static string? Email(string? email)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return null;
        }

        var trimmed = email.Trim();
        var at = trimmed.LastIndexOf('@');
        if (at <= 0 || at == trimmed.Length - 1)
        {
            return "***";
        }

        return string.Concat(trimmed.AsSpan(0, 1), "***", trimmed.AsSpan(at));
    }

    /// <summary><c>+91 98765 43210</c> -> <c>***********10</c> (every digit but the last two masked, separators dropped).</summary>
    public static string? Phone(string? phone)
    {
        if (string.IsNullOrWhiteSpace(phone))
        {
            return null;
        }

        var digits = new string([.. phone.Where(char.IsAsciiDigit)]);
        return digits.Length <= 2 ? new string('*', digits.Length) : new string('*', digits.Length - 2) + digits[^2..];
    }

    /// <summary>Phone numbers in free text have at least this many digits (so dates and amounts stay readable).</summary>
    public const int MinPhoneDigits = 10;

    /// <summary>
    /// Masks every email address (written or spoken) and every phone-like run of at least <see cref="MinPhoneDigits"/>
    /// digits in free text, whether written as digits or spoken as English number words.
    /// </summary>
    public static string Text(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var masked = EmailPattern().Replace(text, m => Email(m.Value) ?? "***");
        masked = SpokenEmailPattern().Replace(masked, m => Email(SpokenEmail(m)) ?? "***");
        masked = SpokenNumberPattern().Replace(masked, MaskSpokenNumber);
        return PhonePattern().Replace(masked, m => m.Value.Count(char.IsAsciiDigit) >= MinPhoneDigits ? Phone(m.Value)! : m.Value);
    }

    /// <summary>"jane dot doe at acme dot com" -> "jane.doe@acme.com".</summary>
    private static string SpokenEmail(Match m) =>
        Written(m.Groups["local"].Value) + "@" + Written(m.Groups["domain"].Value).ToLowerInvariant();

    private static string Written(string spoken) =>
        SpokenSeparator().Replace(spoken, s => s.Value.Trim().ToLowerInvariant() switch
        {
            "dot" or "." => ".",
            "underscore" => "_",
            _ => "-",
        }).Replace(" ", string.Empty, StringComparison.Ordinal);

    /// <summary>A run of number words (and digits) with at least <see cref="MinPhoneDigits"/> digits is masked.</summary>
    private static string MaskSpokenNumber(Match m)
    {
        var digits = new System.Text.StringBuilder();
        var repeat = 1;
        var hasWord = false;
        foreach (Capture token in m.Groups["token"].Captures)
        {
            var word = token.Value.ToLowerInvariant();
            if (word is "double" or "triple")
            {
                repeat = word == "double" ? 2 : 3;
                hasWord = true;
                continue;
            }

            var value = DigitOf(word);
            hasWord |= value.Length == 1 && !char.IsAsciiDigit(word[0]);
            for (var i = 0; i < repeat; i++)
            {
                digits.Append(value);
            }

            repeat = 1;
        }

        return hasWord && digits.Length >= MinPhoneDigits ? Phone(digits.ToString())! : m.Value;
    }

    private static string DigitOf(string word) => word switch
    {
        "zero" or "oh" => "0",
        "one" => "1",
        "two" => "2",
        "three" => "3",
        "four" => "4",
        "five" => "5",
        "six" => "6",
        "seven" => "7",
        "eight" => "8",
        "nine" => "9",
        _ => word,
    };

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}", RegexOptions.CultureInvariant, 200)]
    private static partial Regex EmailPattern();

    /// <summary>
    /// Speech-to-text email forms: "jane at acme dot com", "jane dot doe at the rate acme dot co dot uk",
    /// "jane @ acme.com". The domain needs at least one dot (spoken or written).
    /// </summary>
    [GeneratedRegex(
        @"(?<![\w.@*])(?<local>[a-z0-9][a-z0-9_%+-]*(?:(?:\s+(?:dot|underscore|dash|hyphen)\s+|\.)[a-z0-9_%+-]+)*)"
        + @"(?:\s+at(?:\s+the\s+rate(?:\s+of)?)?\s+|\s*@\s*)"
        + @"(?<domain>[a-z0-9-]+(?:(?:\s+dot\s+|\.)[a-z0-9-]+)*(?:\s+dot\s+|\.)[a-z]{2,})(?![\w])",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 200)]
    private static partial Regex SpokenEmailPattern();

    [GeneratedRegex(@"\s+(?:dot|underscore|dash|hyphen)\s+|\.", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 200)]
    private static partial Regex SpokenSeparator();

    /// <summary>Runs of English digit words, "oh", "double"/"triple" and digit groups, separated by spaces, commas or dashes.</summary>
    [GeneratedRegex(
        @"(?<![\w*])(?:(?:\+|plus)\s*)?(?<token>double|triple|zero|oh|one|two|three|four|five|six|seven|eight|nine|\d+)"
        + @"(?:[\s,\u2013\u2014-]+(?<token>double|triple|zero|oh|one|two|three|four|five|six|seven|eight|nine|\d+)){3,}(?![\w])",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 200)]
    private static partial Regex SpokenNumberPattern();

    [GeneratedRegex(@"\+?\d[\d\s().\u2013\u2014-]{6,}\d", RegexOptions.CultureInvariant, 200)]
    private static partial Regex PhonePattern();
}
