namespace DemoAgent.Core.Api.Sessions;

/// <summary>
/// Widget CAPTCHA rule (TASK 3.6): once one client address hash has opened <see cref="SessionsPerHour"/> widget sessions
/// for a tenant within the last hour, the next request must carry a valid token in <see cref="TokenHeader"/>.
/// CAPTCHA_SESSIONS_PER_HOUR (default 3; 0 turns the rule off).
/// </summary>
public sealed class CaptchaPolicy(int sessionsPerHour, ICaptchaVerifier verifier, TimeProvider? clock = null)
{
    public const int DefaultSessionsPerHour = 3;
    public const string TokenHeader = "X-Captcha-Token";
    public const int MaxTokenLength = 4096;
    public static readonly TimeSpan Window = TimeSpan.FromHours(1);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public int SessionsPerHour { get; } = sessionsPerHour >= 0
        ? sessionsPerHour
        : throw new ArgumentOutOfRangeException(nameof(sessionsPerHour), "CAPTCHA_SESSIONS_PER_HOUR must be 0 or more.");

    public bool Enabled => SessionsPerHour > 0;

    /// <summary>The challenge provider the widget must show (from the verifier).</summary>
    public string Provider => verifier.Provider;

    /// <summary>The provider's public site key, or null.</summary>
    public string? SiteKey => verifier.SiteKey;

    /// <summary>Start of the counting window.</summary>
    public DateTimeOffset WindowStart() => _clock.GetUtcNow() - Window;

    /// <summary>True when <paramref name="recentSessions"/> already reaches the threshold.</summary>
    public bool IsRequired(int recentSessions) => Enabled && recentSessions >= SessionsPerHour;

    /// <summary>True when the request may proceed: below the threshold, or a token that the verifier accepts.</summary>
    public async Task<bool> PassesAsync(int recentSessions, string? token, CancellationToken ct)
    {
        if (!IsRequired(recentSessions))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(token) || token.Length > MaxTokenLength)
        {
            return false;
        }

        return await verifier.VerifyAsync(token, ct).ConfigureAwait(false);
    }
}
