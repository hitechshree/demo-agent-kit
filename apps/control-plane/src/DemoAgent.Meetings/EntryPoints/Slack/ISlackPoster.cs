namespace DemoAgent.Meetings.EntryPoints.Slack;

/// <summary>Posts a message to a Slack <c>response_url</c>. The URL is a bearer secret: never logged.</summary>
public interface ISlackPoster
{
    Task PostAsync(Uri responseUrl, string text, CancellationToken ct);
}
