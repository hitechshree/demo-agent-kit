namespace DemoAgent.Meetings.Domain;

/// <summary>Platform detection from the meeting URL host (03-api.md section 4.4).</summary>
public static class MeetingPlatforms
{
    public const string Zoom = "zoom";
    public const string Teams = "teams";
    public const string Meet = "meet";
    public const int MaxUrlLength = 2000;

    /// <summary>
    /// <c>zoom.us</c>/<c>*.zoom.us</c> -> zoom; <c>teams.microsoft.com</c>/<c>teams.live.com</c> -> teams;
    /// <c>meet.google.com</c> -> meet. Only absolute https URLs without user info; anything else is null.
    /// </summary>
    public static string? Detect(string? meetingUrl)
    {
        if (string.IsNullOrWhiteSpace(meetingUrl) || meetingUrl.Length > MaxUrlLength
            || !Uri.TryCreate(meetingUrl.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length > 0 || !uri.IsDefaultPort)
        {
            return null;
        }

        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        return host switch
        {
            "zoom.us" => Zoom,
            _ when host.EndsWith(".zoom.us", StringComparison.Ordinal) => Zoom,
            "teams.microsoft.com" or "teams.live.com" => Teams,
            "meet.google.com" => Meet,
            _ => null,
        };
    }
}
