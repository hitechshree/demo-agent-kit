using System.Globalization;
using System.Text;
using DemoAgent.Integrations.Data;

namespace DemoAgent.Integrations.Crm;

/// <summary>Brief + visitor -> <see cref="CrmLead"/> (03-api.md section 6).</summary>
public static class CrmLeadMapper
{
    public const string NoteTitle = "AI demo";

    /// <summary>Consumer mail domains are not company domains (no Company association by domain for them).</summary>
    private static readonly HashSet<string> FreeMailDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "gmail.com", "googlemail.com", "yahoo.com", "yahoo.co.in", "outlook.com", "hotmail.com", "live.com", "msn.com",
        "icloud.com", "me.com", "aol.com", "proton.me", "protonmail.com", "gmx.com", "zoho.com", "yandex.com", "mail.com",
        "rediffmail.com",
    };

    /// <summary>The lead, or null when the visitor has no usable email (nothing to upsert by).</summary>
    public static CrmLead? Map(LeadSource source, Uri briefLink, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(briefLink);
        var email = source.Email?.Trim();
        if (string.IsNullOrEmpty(email) || !System.Net.Mail.MailAddress.TryCreate(email, out var address) || address.Address != email)
        {
            return null;
        }

        var (first, last) = SplitName(source.Name);
        var nextStep = source.NextStep is { Length: > CrmFields.NextStepMaxLength } step ? step[..CrmFields.NextStepMaxLength] : source.NextStep;
        return new CrmLead(email, first, last, Clean(source.Company), CompanyDomain(email), Clean(source.Role), source.LeadScore,
            nextStep, NoteTitle, NoteBody(source, briefLink), at);
    }

    /// <summary>"Priya Raman Iyer" -> ("Priya", "Raman Iyer"); a single word is the first name; blank -> (null, null).</summary>
    public static (string? First, string? Last) SplitName(string? name)
    {
        var trimmed = Clean(name);
        if (trimmed is null)
        {
            return (null, null);
        }

        var space = trimmed.IndexOf(' ', StringComparison.Ordinal);
        return space < 0 ? (trimmed, null) : (trimmed[..space], trimmed[(space + 1)..].Trim());
    }

    /// <summary>The email's domain unless it is a consumer mail provider.</summary>
    public static string? CompanyDomain(string email)
    {
        ArgumentNullException.ThrowIfNull(email);
        var at = email.LastIndexOf('@');
        var domain = at < 0 ? null : email[(at + 1)..].ToLowerInvariant();
        return domain is null || FreeMailDomains.Contains(domain) ? null : domain;
    }

    public static string NoteBody(LeadSource source, Uri briefLink)
    {
        ArgumentNullException.ThrowIfNull(source);
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"AI demo brief (lead score: {source.LeadScore})").AppendLine().AppendLine();
        text.AppendLine(source.Summary.Trim());
        if (!string.IsNullOrWhiteSpace(source.NextStep))
        {
            text.AppendLine().Append("Next step: ").AppendLine(source.NextStep.Trim());
        }

        text.AppendLine().Append("Full brief: ").Append(briefLink.AbsoluteUri);
        return text.ToString();
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
