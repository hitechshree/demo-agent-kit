using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DemoAgent.PostProcessing.Briefs;
using DemoAgent.Shared.Contracts;

namespace DemoAgent.PostProcessing.Delivery;

/// <summary>
/// Renders a stored brief for people: the HTML email (template <c>Delivery/Templates/brief-email.html</c>, every value
/// HTML-encoded) with a plain-text alternative, and the Slack message (Slack control characters escaped, so a buyer's
/// words cannot become mentions or links). The brief already has the buyer's email masked.
/// </summary>
public static partial class BriefRenderer
{
    private const int MaxListItems = 8;

    private static readonly Lazy<string> Template = new(() =>
    {
        using var stream = typeof(BriefRenderer).Assembly.GetManifestResourceStream("DemoAgent.PostProcessing.Delivery.Templates.brief-email.html")
            ?? throw new InvalidOperationException("The brief email template is not embedded.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    public static EmailMessage Email(Brief brief, string appName, IReadOnlyList<string> to)
    {
        ArgumentNullException.ThrowIfNull(brief);
        var score = BriefAssembler.Wire(brief.LeadScore);
        var subject = $"[{score.ToUpperInvariant()}] AI demo brief: {BuyerTitle(brief)}";
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["subject"] = Enc(subject),
            ["app"] = Enc(appName),
            ["buyer"] = Enc(BuyerTitle(brief)),
            ["buyer_details"] = Enc(BuyerDetails(brief)),
            ["score"] = Enc(score),
            ["score_color"] = ScoreColor(brief.LeadScore),
            ["summary"] = Enc(brief.Summary),
            ["use_case"] = Enc(brief.UseCase),
            ["sections"] = Sections(brief),
            ["console_url"] = Enc(SafeLink(brief.Links?.Console) ?? "#"),
        };
        var html = Placeholder().Replace(Template.Value, m => values[m.Groups[1].Value]);
        return new EmailMessage(to, subject.ReplaceLineEndings(" "), html, PlainText(brief, appName));
    }

    /// <summary>Slack incoming-webhook payload (<c>{"text": "..."}</c>, mrkdwn).</summary>
    public static string Slack(Brief brief, string appName)
    {
        ArgumentNullException.ThrowIfNull(brief);
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"*{Esc(BriefAssembler.Wire(brief.LeadScore).ToUpperInvariant())} lead* from an AI demo of {Esc(appName)}: *{Esc(BuyerTitle(brief))}*");
        if (BuyerDetails(brief) is { Length: > 0 } details)
        {
            sb.Append('\n').Append(Esc(details));
        }

        sb.Append("\n>").Append(Esc(brief.Summary).ReplaceLineEndings("\n>"));
        Bullets(sb, "Score reasons", brief.LeadScoreReasons);
        Bullets(sb, "Questions", brief.Questions?.Select(q => q.Text));
        if (brief.NextStep is { Length: > 0 } next)
        {
            sb.Append("\n*Next step:* ").Append(Esc(next));
        }

        if (SafeLink(brief.Links?.Console) is { } console)
        {
            sb.Append("\n<").Append(console).Append("|Open in console>");
        }

        return new JsonObject { ["text"] = sb.ToString() }.ToJsonString();
    }

    private static string PlainText(Brief brief, string appName)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"AI demo brief ({appName}): {BuyerTitle(brief)}\n{BuyerDetails(brief)}\n");
        sb.Append(CultureInfo.InvariantCulture, $"Lead score: {BriefAssembler.Wire(brief.LeadScore)}\n\n{brief.Summary}\n\nUse case: {brief.UseCase}\n");
        foreach (var (title, items) in Lists(brief))
        {
            sb.Append('\n').Append(title).Append(":\n");
            foreach (var item in items)
            {
                sb.Append("- ").Append(item).Append('\n');
            }
        }

        if (SafeLink(brief.Links?.Console) is { } console)
        {
            sb.Append("\nOpen in console: ").Append(console).Append('\n');
        }

        return sb.ToString();
    }

    private static string Sections(Brief brief)
    {
        var sb = new StringBuilder();
        foreach (var (title, items) in Lists(brief))
        {
            sb.Append("<h2 style=\"font-size:15px;margin:16px 0 6px;\">").Append(Enc(title)).Append("</h2><ul style=\"margin:0;padding-left:20px;font-size:14px;line-height:1.5;\">");
            foreach (var item in items)
            {
                sb.Append("<li>").Append(Enc(item)).Append("</li>");
            }

            sb.Append("</ul>");
        }

        return sb.ToString();
    }

    private static IEnumerable<(string Title, IReadOnlyList<string> Items)> Lists(Brief brief)
    {
        var lists = new (string, IEnumerable<string>?)[]
        {
            ("Why this score", brief.LeadScoreReasons),
            ("Questions asked", brief.Questions?.Select(q => q.Answered ? q.Text : q.Text + " (not answered)")),
            ("Objections", brief.Objections),
            ("Qualification", brief.Qualification?.Where(kv => !string.IsNullOrWhiteSpace(kv.Value)).Select(kv => $"{kv.Key}: {kv.Value}")),
            ("Features viewed", brief.FeaturesViewed?.Select(f => string.Create(CultureInfo.InvariantCulture, $"{f.Feature} ({Math.Round(f.Seconds)} s)"))),
            ("Open questions to follow up", brief.OpenQuestions),
            ("Next step", brief.NextStep is { Length: > 0 } n ? [n] : null),
            ("Suggested follow-up question", brief.FollowUpQuestion is { Length: > 0 } f ? [f] : null),
        };
        foreach (var (title, items) in lists)
        {
            var list = items?.Where(i => !string.IsNullOrWhiteSpace(i)).Take(MaxListItems).ToList();
            if (list is { Count: > 0 })
            {
                yield return (title, list);
            }
        }
    }

    private static void Bullets(StringBuilder sb, string title, IEnumerable<string>? items)
    {
        var list = items?.Where(i => !string.IsNullOrWhiteSpace(i)).Take(MaxListItems).ToList();
        if (list is not { Count: > 0 })
        {
            return;
        }

        sb.Append("\n*").Append(title).Append(":*");
        foreach (var item in list)
        {
            sb.Append("\n• ").Append(Esc(item.ReplaceLineEndings(" ")));
        }
    }

    private static string BuyerTitle(Brief brief)
    {
        var name = brief.Buyer.Name is { Length: > 0 } n ? n : "Unknown buyer";
        return brief.Buyer.Company is { Length: > 0 } c ? $"{name} ({c})" : name;
    }

    private static string BuyerDetails(Brief brief) =>
        string.Join(" · ", new[] { brief.Buyer.Role, brief.Buyer.EmailMasked }.Where(s => !string.IsNullOrWhiteSpace(s)));

    private static string ScoreColor(LeadScore score) => score switch
    {
        LeadScore.Hot => "#c92a2a",
        LeadScore.Warm => "#e67700",
        LeadScore.Cold => "#1c7ed6",
        _ => "#616e7c",
    };

    /// <summary>Only http(s) links are rendered.</summary>
    private static string? SafeLink(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri.AbsoluteUri
            : null;

    private static string Enc(string? value) => WebUtility.HtmlEncode(value ?? "");

    /// <summary>Slack mrkdwn escaping: &amp;, &lt; and &gt; (blocks &lt;!channel&gt;, &lt;@user&gt; and links).</summary>
    public static string Esc(string? value) =>
        (value ?? "").Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);

    [GeneratedRegex(@"\{\{([a-z_]+)\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();
}
