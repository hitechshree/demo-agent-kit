using System.Security.Claims;

namespace DemoAgent.Core.Api.Users;

/// <summary>
/// Whether <c>GET /v1/users/me</c> may bind an invitation to the token's <c>email</c> claim (DB review M3). Strict by
/// default: the IdP must send <c>email_verified = true</c>. <c>AUTH_REQUIRE_EMAIL_VERIFIED=false</c> allows IdPs that
/// never send the claim (only an explicit <c>false</c> is still refused).
/// </summary>
public static class InvitationBinding
{
    public const string RequireEmailVerifiedKey = "AUTH_REQUIRE_EMAIL_VERIFIED";
    public const string EmailVerifiedClaim = "email_verified";

    public static bool RequireEmailVerified(IConfiguration configuration) =>
        !bool.TryParse(configuration[RequireEmailVerifiedKey], out var require) || require;

    public static bool MayBind(ClaimsPrincipal user, bool requireEmailVerified)
    {
        var value = user.FindFirst(EmailVerifiedClaim)?.Value;
        if (value is null)
        {
            return !requireEmailVerified;
        }

        return bool.TryParse(value, out var verified) && verified;
    }
}
