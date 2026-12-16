namespace DemoAgent.Meetings.EntryPoints.Slack;

/// <summary>Hosts a Slack <c>response_url</c> may point to (SLACK_WEBHOOK_HOSTS, default <c>hooks.slack.com</c>).</summary>
public sealed class SlackHosts(string? configured)
{
    public const string Default = "hooks.slack.com";

    private readonly HashSet<string> _hosts = (string.IsNullOrWhiteSpace(configured) ? Default : configured)
        .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Select(h => h.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);

    public bool Allows(Uri? url) =>
        url is { IsAbsoluteUri: true } && url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort && url.UserInfo.Length == 0
        && _hosts.Contains(url.IdnHost.ToLowerInvariant());
}
