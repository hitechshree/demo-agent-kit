namespace DemoAgent.Meetings.EntryPoints.Calendar;

/// <summary>PATCH /v1/meetings/calendar/connections/{id}.</summary>
public sealed record CalendarUpdateRequest(string? AutoJoinRule, Guid? AppId);
