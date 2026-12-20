namespace DemoAgent.Meetings.EntryPoints.Slack;

public enum SlackCheck
{
    Valid,
    Malformed,
    Stale,
    BadSignature,
}
