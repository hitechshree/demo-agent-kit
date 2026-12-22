namespace DemoAgent.Meetings.EntryPoints.Calendar;

/// <summary>
/// The parts of a calendar event the auto-join rule needs. <see cref="LinkCandidates"/> holds text that may contain the
/// meeting URL (conference links, location, description): never logged.
/// </summary>
public sealed record CalendarEventInfo(
    string Id, string? Title, DateTimeOffset Start, bool Cancelled, IReadOnlyList<string> AttendeeEmails,
    IReadOnlyList<string> LinkCandidates)
{
    public override string ToString() => $"CalendarEventInfo {{ Id = {Id}, Start = {Start:O}, Cancelled = {Cancelled} }}";
}
