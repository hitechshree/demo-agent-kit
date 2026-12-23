using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DemoAgent.Shared.Security;

namespace DemoAgent.PostProcessing.Briefs;

/// <summary>
/// Handling of text that people in a session said, typed or chose (ADR 0046). In the prompt it must not open or close
/// the <c>untrusted_*</c> tags (as the worker's <c>neutralize_untrusted</c>); in the stored brief it must not carry
/// clickable links or addresses a prompt injection could plant for sales to click.
/// </summary>
public static partial class UntrustedText
{
    public const string LinkRemoved = "[link removed]";

    /// <summary>
    /// NFKC (plus an explicit fold of fullwidth and small-form ASCII, which invariant-globalization builds do not
    /// normalize), no format characters, and every <c>&lt;</c> that starts an <c>untrusted_</c> tag escaped.
    /// </summary>
    public static string Neutralize(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var normalized = text.Normalize(NormalizationForm.FormKC);
        var sb = new StringBuilder(normalized.Length);
        foreach (var c in normalized.Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.Format))
        {
            sb.Append(Fold(c));
        }

        return TagLike().Replace(sb.ToString(), "&lt;");
    }

    /// <summary>
    /// Free text for the stored brief: emails and phone numbers masked (<see cref="PiiMask.Text"/>), URLs and domains
    /// with a path replaced by <see cref="LinkRemoved"/>, and the dots of bare domains and email-like strings defanged
    /// (<c>acme[.]com</c>) so mail and chat clients do not turn them into links.
    /// </summary>
    public static string Safe(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        // Links first (so their parts are not read as spoken emails), then masking, then defanging what is left.
        var withoutLinks = Url().Replace(text, LinkRemoved);
        withoutLinks = BareDomain().Replace(withoutLinks, m => m.Groups["path"].Length > 0 ? LinkRemoved : m.Value);
        return BareDomain().Replace(PiiMask.Text(withoutLinks), m => m.Value.Replace(".", "[.]", StringComparison.Ordinal));
    }

    private static char Fold(char c) => c switch
    {
        >= '\uFF01' and <= '\uFF5E' => (char)(c - 0xFEE0),
        '\uFE64' => '<',
        '\uFE65' => '>',
        '\u3000' => ' ',
        _ => c,
    };

    [GeneratedRegex(@"<(?=\s*/?\s*untrusted_)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 200)]
    private static partial Regex TagLike();

    [GeneratedRegex(@"\b(?:(?:https?|hxxps?|ftp|file|javascript|data):/*|www\.)[^\s<>""'()\[\]{}]+",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 200)]
    private static partial Regex Url();

    [GeneratedRegex(
        @"(?<![\w.-])(?:[a-z0-9-]+\.)+(?-i:com|net|org|io|co|ai|dev|app|info|biz|xyz|me|ly|link|site|online|top|us|uk|in|de|ru|cn|gl|gg|to|cc|sh|so|tv)\b(?<path>/[^\s<>""']*)?",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 200)]
    private static partial Regex BareDomain();
}
