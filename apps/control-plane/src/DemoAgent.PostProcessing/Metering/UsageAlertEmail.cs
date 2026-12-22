using System.Globalization;
using System.Net;
using DemoAgent.PostProcessing.Delivery;
using DemoAgent.Shared.Email;
using DemoAgent.Shared.Metering;

namespace DemoAgent.PostProcessing.Metering;

/// <summary>The 80 % / 100 % usage alert email (plain text and HTML; tenant text is HTML-encoded).</summary>
public static class UsageAlertEmail
{
    public static EmailMessage Render(UsageAlertLevel level, UsageMonth usage, int allowance, string consoleUrl, IReadOnlyList<string> to)
    {
        ArgumentNullException.ThrowIfNull(usage);
        var month = usage.Month.ToString("MMMM yyyy", CultureInfo.InvariantCulture);
        var used = usage.Minutes.ToString("0", CultureInfo.InvariantCulture);
        var percent = UsageMath.Percent(usage.Minutes, allowance).ToString(CultureInfo.InvariantCulture);
        var subject = level == UsageAlertLevel.Reached
            ? $"Demo Agent: monthly demo minutes used up ({month})"
            : $"Demo Agent: {UsageMath.WarningPercent}% of monthly demo minutes used ({month})";
        var consequence = level != UsageAlertLevel.Reached
            ? "No action is needed yet; demos keep running."
            : usage.HardStop
                ? "The hard stop is on, so new demos are refused until next month or until the allowance is raised."
                : "Demos keep running; minutes above the allowance are reported in the monthly billing export.";
        var summary = $"{usage.TenantName} has used {used} of {allowance} demo minutes ({percent}%) in {month}.";
        var link = consoleUrl.TrimEnd('/') + "/";
        var text = $"{summary}\n{consequence}\n\nUsage and the billing export: {link}\n";
        var html = $"<p>{WebUtility.HtmlEncode(summary)}</p><p>{WebUtility.HtmlEncode(consequence)}</p>"
            + $"<p><a href=\"{WebUtility.HtmlEncode(link)}\">Open the admin console</a></p>";
        return new EmailMessage(to, subject, html, text);
    }
}
