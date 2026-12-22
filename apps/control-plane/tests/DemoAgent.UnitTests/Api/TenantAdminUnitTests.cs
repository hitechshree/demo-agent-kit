using System.Security.Claims;
using System.Text.Json;
using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Auth;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Core.Api.Endpoints;
using DemoAgent.Core.Api.Maps;
using DemoAgent.Core.Api.Tenants;
using DemoAgent.Core.Api.Users;
using DemoAgent.Shared.Email;
using Microsoft.Extensions.Logging.Abstractions;

namespace DemoAgent.UnitTests.Api;

/// <summary>ADR 0041 helpers: access rules, roles, TOTP secrets, login hints, invitation email.</summary>
public sealed class TenantAdminUnitTests
{
    private static ClaimsPrincipal Principal(params string[] roles) =>
        new(new ClaimsIdentity([new Claim("sub", "s"), .. roles.Select(r => new Claim("role", r))], "Bearer", "sub", "role"));

    [Fact]
    public void Suspended_tenants_and_removed_users_are_refused()
    {
        var suspended = Assert.Throws<ApiException>(() => AccessRules.Apply(Principal("owner"), new TenantAccessInfo("suspended", null, null)));
        Assert.Equal(403, suspended.Status);
        var removed = Assert.Throws<ApiException>(() => AccessRules.Apply(Principal("owner"), new TenantAccessInfo("active", "owner", "removed")));
        Assert.Contains("removed", removed.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("owner", "viewer", "viewer")]
    [InlineData("viewer", "owner", "viewer")]
    [InlineData("admin", "editor", "editor")]
    public void A_user_row_caps_the_token_role(string token, string row, string expected)
    {
        var user = AccessRules.Apply(Principal(token), new TenantAccessInfo("active", row, "active"));
        Assert.Equal([expected], user.FindAll("role").Select(c => c.Value));
        Assert.True(user.IsInRole(expected));
        Assert.Equal("s", user.Identity?.Name);
    }

    [Fact]
    public void Without_an_active_user_row_the_token_role_stands()
    {
        var principal = Principal("admin");
        Assert.Same(principal, AccessRules.Apply(principal, new TenantAccessInfo("active", null, null)));
        Assert.Same(principal, AccessRules.Apply(principal, new TenantAccessInfo("active", "viewer", "invited")));
        Assert.Same(principal, AccessRules.Apply(principal, new TenantAccessInfo(null, null, null)));
        Assert.Empty(AccessRules.Apply(Principal(), new TenantAccessInfo("active", "owner", "active")).FindAll("role"));
    }

    [Fact]
    public void Roles_rank_and_validate()
    {
        Assert.Equal(-1, Roles.Rank("root"));
        Assert.Equal(-1, Roles.Rank(null));
        Assert.Equal(3, Roles.Rank(Roles.Owner));
        Assert.True(Roles.IsKnown("editor"));
        Assert.Equal(["admin", "owner"], Roles.AtLeast(Roles.Admin));
        Assert.Throws<ArgumentOutOfRangeException>(() => Roles.AtLeast("root"));
    }

    [Theory]
    [InlineData("JBSWY3DPEHPK3PXP", true)]
    [InlineData("jbsw y3dp ehpk 3pxp", true)]
    [InlineData("JBSWY3DPEHPK3PXP====", true)]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("SHORT", false)]
    [InlineData("JBSWY3DPEHPK3PX1", false)]
    public void Totp_secrets_must_be_base32(string? value, bool valid) => Assert.Equal(valid, TotpSecrets.IsValid(value));

    [Fact]
    public void Totp_secrets_are_normalized()
    {
        Assert.Equal("JBSWY3DPEHPK3PXP", TotpSecrets.Normalize(" jbsw y3dp ehpk 3pxp= "));
        Assert.Null(TotpSecrets.Normalize("  "));
    }

    private static TargetApp App(string? script) => new()
    {
        Id = Guid.NewGuid(), TenantId = Guid.NewGuid(), Name = "A", BaseUrl = "https://a.test", UrlAllowlist = ["https://a.test/**"],
        LoginMethod = "password", CredentialRef = "r", LoginScript = script is null ? null : JsonDocument.Parse(script),
    };

    private static ProductMap Map(string[] globs, string? marker) => new()
    {
        Id = Guid.NewGuid(), TenantId = Guid.NewGuid(), AppId = Guid.NewGuid(), Version = 1, Status = "published", Source = "manual",
        LoginUrlGlobs = globs, HomeMarker = marker,
    };

    [Fact]
    public void App_login_hints_win_over_the_map_field_by_field()
    {
        var map = Map(["https://a.test/signin**"], "Home");
        var fromMap = LoginHints.Of(map, App(null));
        Assert.Equal(["https://a.test/signin**"], fromMap.LoginUrlGlobs);
        Assert.Equal("Home", fromMap.HomeMarker);
        var hints = LoginHints.Of(map, App("""{"home_marker":"Dashboard"}"""));
        Assert.Equal(["https://a.test/signin**"], hints.LoginUrlGlobs);
        Assert.Equal("Dashboard", hints.HomeMarker);
        Assert.Equal(["https://a.test/login**"], LoginHints.Of(map, App("""{"login_url_globs":["https://a.test/login**"]}""")).LoginUrlGlobs);
        Assert.Equal(string.Empty, LoginHints.Of(Map([], null), App(null)).HomeMarker);
    }

    [Fact]
    public void Merge_keeps_other_keys_and_only_changes_given_fields()
    {
        var original = JsonDocument.Parse("""{"steps":[1],"home_marker":"Old"}""");
        Assert.Same(original, LoginHints.Merge(original, null, null));
        var merged = LoginHints.Merge(original, ["https://a.test/login**"], null)!.RootElement;
        Assert.Equal("Old", merged.GetProperty("home_marker").GetString());
        Assert.Equal(1, merged.GetProperty("steps").GetArrayLength());
        Assert.Equal("https://a.test/login**", merged.GetProperty("login_url_globs")[0].GetString());
        var cleared = LoginHints.Merge(null, [], "")!.RootElement;
        Assert.Equal(0, cleared.GetProperty("login_url_globs").GetArrayLength());
        Assert.Equal("", cleared.GetProperty("home_marker").GetString());
        Assert.Empty(LoginHints.OfApp(App("[]")).LoginUrlGlobs);
    }

    private sealed class Mail(bool enabled, bool fail = false) : IEmailSender
    {
        public List<EmailMessage> Sent { get; } = [];

        public bool Enabled => enabled;

        public Task SendAsync(EmailMessage message, CancellationToken ct)
        {
            if (fail)
            {
                throw new InvalidOperationException("smtp down");
            }

            Sent.Add(message);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Invitation_email_links_to_the_console_and_escapes_html()
    {
        var mail = new Mail(true);
        var mailer = new InvitationMailer(mail, "https://console.test/", NullLogger<InvitationMailer>.Instance);
        Assert.True(await mailer.SendAsync("ana@acme.test", "<Ana>", "Acme & Co", "admin", default));
        var message = Assert.Single(mail.Sent);
        Assert.Equal(["ana@acme.test"], message.To);
        Assert.Contains("https://console.test/", message.Text, StringComparison.Ordinal);
        Assert.Contains("&lt;Ana&gt;", message.Html, StringComparison.Ordinal);
        Assert.Contains("Acme &amp; Co", message.Html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Disabled_or_failing_email_does_not_fail_the_invitation()
    {
        Assert.False(await new InvitationMailer(new Mail(false), "x", NullLogger<InvitationMailer>.Instance).SendAsync("a@b.test", "A", "T", "viewer", default));
        Assert.False(await new InvitationMailer(new Mail(true, fail: true), "x", NullLogger<InvitationMailer>.Instance).SendAsync("a@b.test", "A", "T", "viewer", default));
    }

    [Fact]
    public void Widget_keys_are_random_and_publishable()
    {
        var a = TenantAdminStore.NewWidgetKey();
        Assert.Matches("^pk_live_[0-9a-f]{24}$", a);
        Assert.NotEqual(a, TenantAdminStore.NewWidgetKey());
    }

    [Fact]
    public void Plain_text_rejects_control_characters()
    {
        Assert.True(TenantRules.PlainText("Acme"));
        Assert.False(TenantRules.PlainText("Acme\r\nBcc: x"));
        Assert.False(TenantRules.PlainText(null));
    }
}
