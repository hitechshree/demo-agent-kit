using System.Text.RegularExpressions;
using DemoAgent.Meetings.Domain;

namespace DemoAgent.Meetings.EntryPoints.Calendar;

/// <summary>Finds the first Zoom, Teams or Meet link in an event's conference fields, location or description.</summary>
public static partial class MeetingLinks
{
    public static string? Find(IEnumerable<string> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        foreach (var text in candidates)
        {
            foreach (Match match in UrlPattern().Matches(text.Length > 20_000 ? text[..20_000] : text))
            {
                var url = match.Value.TrimEnd('.', ',', ';', ')', ']', '>', '"', '\'');
                if (MeetingPlatforms.Detect(url) is not null)
                {
                    return url;
                }
            }
        }

        return null;
    }

    [GeneratedRegex("https://[^\\s\"'<>]+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex UrlPattern();
}
