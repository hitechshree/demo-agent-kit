using DemoAgent.Shared.Http;
using DemoAgent.Shared.Tenancy;

namespace DemoAgent.Core.Api.Api;

public static class TenantExtensions
{
    /// <summary>The request's tenant (from the token, hard rule 7). Endpoints behind auth always have one.</summary>
    public static Guid Require(this ITenantContext tenant)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        return tenant.TenantId ?? throw new ApiException(ErrorCodes.Unauthorized, 401, "Unauthorized", "No tenant on the request.");
    }
}
