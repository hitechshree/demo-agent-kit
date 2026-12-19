namespace DemoAgent.Meetings.EntryPoints.Calendar;

/// <summary>POST /v1/meetings/calendar/authorize.</summary>
public sealed record CalendarAuthorizeRequest(string? Provider);
