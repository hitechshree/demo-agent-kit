using System.Globalization;

namespace DemoAgent.Meetings.EntryPoints.Slack;

/// <summary>
/// Parsed text of <c>/demo-agent join &lt;url&gt; [at &lt;HH:MM&gt;] [app &lt;name&gt;]</c> (task 2.5). <c>help</c> or an empty
/// text asks for usage; anything unparseable carries <see cref="Error"/>. The URL is held only in memory.
/// </summary>
public sealed record SlackCommand(string Verb, string? MeetingUrl, TimeOnly? At, string? AppName, string? Error)
{
    public const string Join = "join";
    public const string Help = "help";
    public const string Usage = "Usage: `/demo-agent join <meeting link> [at HH:MM] [app <name>]`";

    /// <summary>Never prints the meeting URL.</summary>
    public override string ToString() => $"SlackCommand {{ Verb = {Verb}, At = {At}, AppName = {AppName} }}";

    public static SlackCommand Parse(string? text)
    {
        var tokens = (text ?? "").Split((char[])[' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0 || tokens[0].Equals(Help, StringComparison.OrdinalIgnoreCase))
        {
            return new SlackCommand(Help, null, null, null, null);
        }

        if (!tokens[0].Equals(Join, StringComparison.OrdinalIgnoreCase))
        {
            return Fail($"Unknown command `{Clip(tokens[0])}`. {Usage}");
        }

        if (tokens.Length < 2)
        {
            return Fail($"Please add the meeting link. {Usage}");
        }

        var url = Unwrap(tokens[1]);
        TimeOnly? at = null;
        string? app = null;
        for (var i = 2; i < tokens.Length; i++)
        {
            if (tokens[i].Equals("at", StringComparison.OrdinalIgnoreCase) && at is null && i + 1 < tokens.Length)
            {
                if (!TimeOnly.TryParseExact(tokens[i + 1], ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None,
                        out var time))
                {
                    return Fail($"`{Clip(tokens[i + 1])}` is not a time; use 24-hour HH:MM. {Usage}");
                }

                at = time;
                i++;
            }
            else if (tokens[i].Equals("app", StringComparison.OrdinalIgnoreCase) && app is null && i + 1 < tokens.Length)
            {
                // The app name runs until an "at" that is followed by a time, or the end.
                var parts = new List<string>();
                while (i + 1 < tokens.Length && !(tokens[i + 1].Equals("at", StringComparison.OrdinalIgnoreCase) && at is null))
                {
                    parts.Add(tokens[++i]);
                }

                app = string.Join(' ', parts);
                if (app.Length is 0 or > 200)
                {
                    return Fail($"Please give the app name after `app`. {Usage}");
                }
            }
            else
            {
                return Fail($"I did not understand `{Clip(tokens[i])}`. {Usage}");
            }
        }

        return new SlackCommand(Join, url, at, app, null);
    }

    /// <summary>Slack may send links as <c>&lt;https://...&gt;</c> or <c>&lt;https://...|label&gt;</c>.</summary>
    public static string Unwrap(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        if (token.Length > 2 && token[0] == '<' && token[^1] == '>')
        {
            var inner = token[1..^1];
            var bar = inner.IndexOf('|', StringComparison.Ordinal);
            return bar >= 0 ? inner[..bar] : inner;
        }

        return token;
    }

    private static SlackCommand Fail(string error) => new(Join, null, null, null, error);

    // Echoed tokens are short and never the URL token (index 1), which is not echoed.
    private static string Clip(string token) => token.Length > 20 ? token[..20] + "..." : token.Replace("`", "", StringComparison.Ordinal);
}
