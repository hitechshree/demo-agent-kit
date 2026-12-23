namespace DemoAgent.Core.Api.Sessions;

/// <summary>Test double (hard rule 11): accepts exactly <see cref="PassToken"/>. Registered only in local/dev/test.</summary>
public sealed class FakeCaptchaVerifier : ICaptchaVerifier
{
    public const string PassToken = "fake-captcha-pass";
    public const string FakeSiteKey = "fake-site-key";

    public string Provider => "fake";

    public string? SiteKey => FakeSiteKey;

    public Task<bool> VerifyAsync(string token, CancellationToken ct) =>
        Task.FromResult(string.Equals(token, PassToken, StringComparison.Ordinal));
}
