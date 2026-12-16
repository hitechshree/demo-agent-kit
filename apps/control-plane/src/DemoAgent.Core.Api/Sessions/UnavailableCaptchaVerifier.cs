namespace DemoAgent.Core.Api.Sessions;

/// <summary>
/// Used outside local/dev/test until a real provider adapter exists: every token is rejected, so an address over the
/// hourly threshold cannot open more widget sessions (fails closed rather than trusting a fake).
/// </summary>
public sealed class UnavailableCaptchaVerifier : ICaptchaVerifier
{
    public string Provider => "none";

    public string? SiteKey => null;

    public Task<bool> VerifyAsync(string token, CancellationToken ct) => Task.FromResult(false);
}
