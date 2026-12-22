namespace DemoAgent.Meetings.EntryPoints.Calendar;

/// <summary>POST /v1/meetings/calendar/connections: the code and state the provider returned to the console.</summary>
public sealed record CalendarConnectRequest(string? Code, string? State)
{
    public override string ToString() => "CalendarConnectRequest { }";
}
