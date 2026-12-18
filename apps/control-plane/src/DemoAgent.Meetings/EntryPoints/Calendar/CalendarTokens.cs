namespace DemoAgent.Meetings.EntryPoints.Calendar;

/// <summary>OAuth tokens of a calendar connection; stored only in the secret store, never logged.</summary>
public sealed record CalendarTokens(string AccessToken, string? RefreshToken, DateTimeOffset ExpiresAt)
{
    public const string AccessKey = "access_token";
    public const string RefreshKey = "refresh_token";
    public const string ExpiresKey = "expires_at";

    public override string ToString() => $"CalendarTokens {{ ExpiresAt = {ExpiresAt:O} }}";

    public IReadOnlyDictionary<string, string> ToSecret() => new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [AccessKey] = AccessToken,
        [RefreshKey] = RefreshToken ?? "",
        [ExpiresKey] = ExpiresAt.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    public static CalendarTokens? FromSecret(IReadOnlyDictionary<string, string>? secret)
    {
        if (secret is null || !secret.TryGetValue(AccessKey, out var access) || access.Length == 0)
        {
            return null;
        }

        var refresh = secret.TryGetValue(RefreshKey, out var r) && r.Length > 0 ? r : null;
        var expires = secret.TryGetValue(ExpiresKey, out var e)
                      && long.TryParse(e, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : DateTimeOffset.MinValue;
        return new CalendarTokens(access, refresh, expires);
    }
}
