namespace DemoAgent.Meetings.EntryPoints.Slack;

/// <summary>The payload fields of a slash command the service uses (application/x-www-form-urlencoded).</summary>
public sealed record SlackRequest(string TeamId, string UserId, string Text, string? ResponseUrl)
{
    /// <summary>Never prints the text (it holds the meeting URL) or the response URL (a bearer secret).</summary>
    public override string ToString() => $"SlackRequest {{ TeamId = {TeamId} }}";
}
