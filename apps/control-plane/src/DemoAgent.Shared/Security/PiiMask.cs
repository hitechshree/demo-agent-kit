using System.Text.RegularExpressions;

namespace DemoAgent.Shared.Security;

/// <summary>
/// Masks personal data for logs, events and briefs (hard rule 12): emails as <c>j***@acme.com</c>, phone numbers with
/// all but the last two digits replaced.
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

    /// <summary>Masks every email address and every phone-like run of at least <see cref="MinPhoneDigits"/> digits in free text.</summary>
    public static string Text(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var masked = EmailPattern().Replace(text, m => Email(m.Value) ?? "***");
        return PhonePattern().Replace(masked, m => m.Value.Count(char.IsAsciiDigit) >= MinPhoneDigits ? Phone(m.Value)! : m.Value);
    }

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}", RegexOptions.CultureInvariant, 200)]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"\+?\d[\d\s().-]{6,}\d", RegexOptions.CultureInvariant, 200)]
    private static partial Regex PhonePattern();
}
