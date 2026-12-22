namespace DemoAgent.Core.Api.Auth;

/// <summary>
/// The platform operator role (ADR 0041): a separate <c>ops_role=ops</c> claim in the IdP token, never derived from the
/// tenant <c>role</c> claim. Only <c>/v1/ops</c> routes accept it; they act on the tenant named in the path, never on
/// one from a body or query (hard rule 7), and every write is audit-logged in that tenant.
/// </summary>
public static class OpsAuth
{
    public const string Policy = "ops";
    public const string Claim = "ops_role";
    public const string Value = "ops";
    public const string PathPrefix = "/v1/ops";

    public static IServiceCollection AddOpsAuth(this IServiceCollection services)
    {
        services.AddAuthorizationBuilder().AddPolicy(Policy, p => p.RequireAuthenticatedUser().RequireClaim(Claim, Value));
        return services;
    }
}
