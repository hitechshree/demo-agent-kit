namespace DemoAgent.Meetings.EntryPoints.Widget;

/// <summary>
/// POST /v1/meetings/bots with <c>X-Widget-Key</c>: the buyer's own meeting link ("Join my meeting instead"). The tenant
/// comes from the widget key, never the body; <c>visitor_id</c> is the widget's <c>da_vid</c>.
/// </summary>
public sealed record WidgetJoinRequest(string? MeetingUrl, Guid? AppId, string? VisitorId)
{
    /// <summary>Never prints the meeting URL.</summary>
    public override string ToString() => $"WidgetJoinRequest {{ AppId = {AppId} }}";
}
