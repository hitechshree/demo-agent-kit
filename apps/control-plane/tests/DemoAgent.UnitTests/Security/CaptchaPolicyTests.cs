using DemoAgent.Core.Api.Sessions;

namespace DemoAgent.UnitTests.Security;

public sealed class CaptchaPolicyTests
{
    private sealed class CountingVerifier(bool result) : ICaptchaVerifier
    {
        public int Calls { get; private set; }

        public string Provider => "turnstile";

        public string? SiteKey => "site-key";

        public Task<bool> VerifyAsync(string token, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(result);
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(2, false)]
    [InlineData(3, true)]
    [InlineData(10, true)]
    public void Requires_a_token_from_the_third_session_in_the_window(int recent, bool required)
    {
        var policy = new CaptchaPolicy(3, new FakeCaptchaVerifier());
        Assert.Equal(required, policy.IsRequired(recent));
    }

    [Fact]
    public void Zero_turns_the_rule_off()
    {
        var policy = new CaptchaPolicy(0, new FakeCaptchaVerifier());
        Assert.False(policy.Enabled);
        Assert.False(policy.IsRequired(1000));
    }

    [Fact]
    public void Negative_threshold_is_rejected() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new CaptchaPolicy(-1, new FakeCaptchaVerifier()));

    [Fact]
    public void Window_is_one_hour_back_from_the_clock()
    {
        var now = new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);
        var policy = new CaptchaPolicy(3, new FakeCaptchaVerifier(), new FixedClock(now));
        Assert.Equal(now.AddHours(-1), policy.WindowStart());
    }

    [Fact]
    public async Task Below_the_threshold_passes_without_calling_the_verifier()
    {
        var verifier = new CountingVerifier(false);
        Assert.True(await new CaptchaPolicy(3, verifier).PassesAsync(2, null, default));
        Assert.Equal(0, verifier.Calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Missing_token_fails_without_calling_the_verifier(string? token)
    {
        var verifier = new CountingVerifier(true);
        Assert.False(await new CaptchaPolicy(3, verifier).PassesAsync(3, token, default));
        Assert.Equal(0, verifier.Calls);
    }

    [Fact]
    public async Task Oversized_token_fails_without_calling_the_verifier()
    {
        var verifier = new CountingVerifier(true);
        Assert.False(await new CaptchaPolicy(3, verifier).PassesAsync(3, new string('x', CaptchaPolicy.MaxTokenLength + 1), default));
        Assert.Equal(0, verifier.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Over_the_threshold_the_verifier_decides(bool verdict)
    {
        var verifier = new CountingVerifier(verdict);
        Assert.Equal(verdict, await new CaptchaPolicy(3, verifier).PassesAsync(5, "token", default));
        Assert.Equal(1, verifier.Calls);
    }

    [Fact]
    public async Task Fake_verifier_accepts_only_its_pass_token()
    {
        var fake = new FakeCaptchaVerifier();
        Assert.True(await fake.VerifyAsync(FakeCaptchaVerifier.PassToken, default));
        Assert.False(await fake.VerifyAsync("anything-else", default));
    }

    [Fact]
    public async Task Unavailable_verifier_fails_closed()
    {
        Assert.False(await new UnavailableCaptchaVerifier().VerifyAsync(FakeCaptchaVerifier.PassToken, default));
    }

    [Fact]
    public void Policy_exposes_the_verifier_challenge_for_the_widget()
    {
        var policy = new CaptchaPolicy(3, new CountingVerifier(true));
        Assert.Equal("turnstile", policy.Provider);
        Assert.Equal("site-key", policy.SiteKey);
        Assert.Equal(("fake", FakeCaptchaVerifier.FakeSiteKey), (new FakeCaptchaVerifier().Provider, new FakeCaptchaVerifier().SiteKey));
        Assert.Equal(("none", (string?)null), (new UnavailableCaptchaVerifier().Provider, new UnavailableCaptchaVerifier().SiteKey));
    }
}
