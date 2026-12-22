namespace DemoAgent.Core.Api.Sessions;

/// <summary>
/// Verifies a CAPTCHA token the widget obtained from the challenge provider (TASK 3.6, ADR 0028). No real provider is
/// wired yet: <see cref="FakeCaptchaVerifier"/> in local/dev/test, <see cref="UnavailableCaptchaVerifier"/> elsewhere.
/// </summary>
public interface ICaptchaVerifier
{
    /// <summary>
    /// Challenge provider the widget must show (<c>turnstile</c>, <c>hcaptcha</c>, <c>fake</c>; <c>none</c> when no
    /// challenge can be solved). Sent in the 429 <c>captcha_required</c> body (ADR 0045).
    /// </summary>
    string Provider { get; }

    /// <summary>The provider's public site key for the widget, or null.</summary>
    string? SiteKey { get; }

    /// <summary>True when the token is valid and unused. Never throws for a bad token; throws only for provider faults.</summary>
    Task<bool> VerifyAsync(string token, CancellationToken ct);
}
