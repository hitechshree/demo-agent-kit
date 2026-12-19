namespace DemoAgent.Meetings.EntryPoints.Calendar;

/// <summary>Answer of the authorize call: where the console sends the browser.</summary>
public sealed record CalendarAuthorizeResponse(Uri AuthorizationUrl);
