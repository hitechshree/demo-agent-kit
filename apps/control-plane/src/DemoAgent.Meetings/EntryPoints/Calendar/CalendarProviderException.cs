namespace DemoAgent.Meetings.EntryPoints.Calendar;

/// <summary>
/// A provider call failed. <see cref="Code"/> is a short safe code (HTTP status or OAuth error code) for
/// calendar_connections.last_error; <see cref="Revoked"/> means the user must connect again (invalid_grant, 401).
/// </summary>
public sealed class CalendarProviderException : Exception
{
    public CalendarProviderException()
        : this("provider_error")
    {
    }

    public CalendarProviderException(string code)
        : this(code, revoked: false)
    {
    }

    public CalendarProviderException(string code, Exception innerException)
        : base("Calendar provider error: " + code, innerException)
    {
        Code = code;
    }

    public CalendarProviderException(string code, bool revoked)
        : base("Calendar provider error: " + code)
    {
        Code = code;
        Revoked = revoked;
    }

    public string Code { get; } = "provider_error";

    public bool Revoked { get; }
}
