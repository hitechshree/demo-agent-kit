namespace DemoAgent.Meetings.Data;

/// <summary>Values of <c>meeting_bots.source</c>: the entry point that created a bot (ADR 0034).</summary>
public static class BotSources
{
    public const string Api = "api";
    public const string Slack = "slack";
    public const string Calendar = "calendar";
    public const string Widget = "widget";
}
