namespace DemoAgent.Meetings.EntryPoints.Calendar;

/// <summary>Result of one calendar sync.</summary>
public sealed record CalendarSyncResult(int Events, int Scheduled, int Cancelled, string Status);
