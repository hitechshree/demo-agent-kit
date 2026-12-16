using System.Security.Claims;
using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Data.Entities;

namespace DemoAgent.Core.Api.Auth;

/// <summary>
/// Applies <see cref="TenantAccessInfo"/> to a signed-in principal (ADR 0041): a suspended tenant or a removed user is
/// refused, and a user row caps the token's role (a demoted user loses rights before the IdP token expires). A caller
/// without a user row keeps the token's role (users provisioned only in the IdP, as before this ADR).
/// </summary>
public static class AccessRules
{
    public static ClaimsPrincipal Apply(ClaimsPrincipal user, TenantAccessInfo access)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(access);
        if (access.TenantStatus == TenantStatuses.Suspended)
        {
            throw ApiException.Forbidden("The tenant is suspended.");
        }

        if (access.UserStatus == UserStatuses.Removed)
        {
            throw ApiException.Forbidden("The user was removed from the tenant.");
        }

        if (access.UserRole is null || access.UserStatus != UserStatuses.Active)
        {
            return user;
        }

        var tokenRank = user.FindAll(AuthSetup.RoleClaim).Select(c => Roles.Rank(c.Value)).DefaultIfEmpty(-1).Max();
        var effective = Math.Min(tokenRank, Roles.Rank(access.UserRole));
        if (effective == tokenRank)
        {
            return user;
        }

        var claims = user.Claims.Where(c => c.Type != AuthSetup.RoleClaim).ToList();
        if (effective >= 0)
        {
            claims.Add(new Claim(AuthSetup.RoleClaim, Roles.All[effective]));
        }

        var identity = user.Identity as ClaimsIdentity;
        return new ClaimsPrincipal(new ClaimsIdentity(claims, identity?.AuthenticationType, identity?.NameClaimType,
            AuthSetup.RoleClaim));
    }
}
