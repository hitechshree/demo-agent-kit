using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Auth;
using DemoAgent.Core.Api.Tenants;
using DemoAgent.Core.Api.Users;
using DemoAgent.Shared.Auth;
using DemoAgent.Shared.Metering;
using DemoAgent.Shared.Security;
using FluentValidation;

namespace DemoAgent.Core.Api.Endpoints;

internal sealed record OpsTenantCreateRequest(
    string Name, string Slug, string Plan, string? Region, int? MonthlyMinutesAllowance, bool? HardStopAtAllowance,
    string[]? AllowedWidgetOrigins, string OwnerEmail, string OwnerDisplayName);

internal sealed record OpsPlanRequest(string Plan, int? MonthlyMinutesAllowance, bool? HardStopAtAllowance);

internal sealed record OpsSuspendRequest(string Reason);

internal sealed record OpsTenantResponse(
    Guid Id, string Name, string Slug, string Plan, string Region, int? MonthlyMinutesAllowance,
    int EffectiveMonthlyMinutesAllowance, bool HardStopAtAllowance, string Status, DateTimeOffset? SuspendedAt, string? WidgetKey,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

internal sealed record OpsTenantCreated(OpsTenantResponse Tenant, Guid OwnerUserId, bool InvitationEmailSent);

internal static class TenantRules
{
    public static readonly string[] Plans = ["starter", "growth", "enterprise", "internal"];
    public static readonly string[] Regions = ["in", "eu", "us"];
    public const int MaxAllowance = 10_000_000;

    public static bool PlainText(string? value) => value is not null && !value.Any(char.IsControl);
}

internal sealed class OpsTenantCreateRequestValidator : AbstractValidator<OpsTenantCreateRequest>
{
    public OpsTenantCreateRequestValidator(UrlPolicy urls)
    {
        RuleLevelCascadeMode = CascadeMode.Stop;
        RuleFor(r => r.Name).NotEmpty().Length(2, 120).Must(TenantRules.PlainText).WithMessage("name must be plain text.");
        RuleFor(r => r.Slug).NotEmpty().Matches("^[a-z0-9-]{3,40}$");
        RuleFor(r => r.Plan).Must(TenantRules.Plans.Contains).WithMessage("plan must be starter, growth, enterprise or internal.");
        RuleFor(r => r.Region).Must(r => r is null || TenantRules.Regions.Contains(r)).WithMessage("region must be in, eu or us.");
        RuleFor(r => r.MonthlyMinutesAllowance).InclusiveBetween(0, TenantRules.MaxAllowance);
        RuleFor(r => r.AllowedWidgetOrigins).Must(o => o is null || o.Length <= 20);
        RuleForEach(r => r.AllowedWidgetOrigins).NotEmpty().MaximumLength(300).Must(urls.IsAllowed)
            .WithMessage("allowed_widget_origins entries must be origins the platform accepts.");
        RuleFor(r => r.OwnerEmail).NotEmpty().MaximumLength(320).EmailAddress();
        RuleFor(r => r.OwnerDisplayName).NotEmpty().MaximumLength(120).Must(TenantRules.PlainText)
            .WithMessage("owner_display_name must be plain text.");
    }
}

internal sealed class OpsPlanRequestValidator : AbstractValidator<OpsPlanRequest>
{
    public OpsPlanRequestValidator()
    {
        RuleFor(r => r.Plan).Must(TenantRules.Plans.Contains).WithMessage("plan must be starter, growth, enterprise or internal.");
        RuleFor(r => r.MonthlyMinutesAllowance).InclusiveBetween(0, TenantRules.MaxAllowance);
    }
}

internal sealed class OpsSuspendRequestValidator : AbstractValidator<OpsSuspendRequest>
{
    public OpsSuspendRequestValidator() => RuleFor(r => r.Reason).NotEmpty().MaximumLength(500);
}

/// <summary>
/// Platform operator API (ADR 0041): <c>/v1/ops/tenants</c>, only for tokens with the separate <c>ops_role=ops</c> claim.
/// The tenant is the <c>{tenantId}</c> path parameter, never a body or query field (hard rule 7); every write is
/// audit-logged in that tenant. Not for tenant admins: their user management is <c>/v1/users</c>.
/// </summary>
internal static class OpsTenantEndpoints
{
    public static void MapOpsTenants(this RouteGroupBuilder v1)
    {
        var group = v1.MapGroup("/ops/tenants").WithTags("Ops").RequireAuthorization(OpsAuth.Policy);
        group.MapPost("", CreateAsync).AddEndpointFilter<ValidationFilter<OpsTenantCreateRequest>>();
        group.MapGet("/{tenantId:guid}", GetAsync);
        group.MapPut("/{tenantId:guid}/plan", ChangePlanAsync).AddEndpointFilter<ValidationFilter<OpsPlanRequest>>();
        group.MapPost("/{tenantId:guid}/suspend", SuspendAsync).AddEndpointFilter<ValidationFilter<OpsSuspendRequest>>();
        group.MapPost("/{tenantId:guid}/reactivate", ReactivateAsync);
    }

    private static async Task<IResult> CreateAsync(OpsTenantCreateRequest body, HttpContext http, TenantAdminStore store,
        InvitationMailer mailer, PlanAllowances plans, CancellationToken ct)
    {
        var draft = new TenantDraft(body.Name, body.Slug, body.Plan, body.Region ?? "in", body.MonthlyMinutesAllowance,
            body.HardStopAtAllowance ?? false, body.AllowedWidgetOrigins ?? []);
        var (tenant, ownerId) = await store.CreateAsync(draft, new OwnerInvite(body.OwnerEmail, body.OwnerDisplayName), Subject(http), ct)
            .ConfigureAwait(false);
        var sent = await mailer.SendAsync(body.OwnerEmail, body.OwnerDisplayName, tenant.Name, Roles.Owner, ct).ConfigureAwait(false);
        return Results.Created($"/v1/ops/tenants/{tenant.Id}", new OpsTenantCreated(ToResponse(tenant, plans), ownerId, sent));
    }

    private static async Task<IResult> GetAsync(Guid tenantId, TenantAdminStore store, PlanAllowances plans, CancellationToken ct) =>
        Results.Ok(ToResponse(await store.GetAsync(tenantId, ct).ConfigureAwait(false) ?? throw ApiException.NotFound("Tenant"), plans));

    private static async Task<IResult> ChangePlanAsync(Guid tenantId, OpsPlanRequest body, HttpContext http, TenantAdminStore store,
        PlanAllowances plans, CancellationToken ct)
    {
        var tenant = await store.ChangePlanAsync(tenantId, new PlanChange(body.Plan, body.MonthlyMinutesAllowance,
            body.HardStopAtAllowance), Subject(http), ct).ConfigureAwait(false) ?? throw ApiException.NotFound("Tenant");
        return Results.Ok(ToResponse(tenant, plans));
    }

    private static Task<IResult> SuspendAsync(Guid tenantId, OpsSuspendRequest body, HttpContext http, TenantAdminStore store,
        TenantAccess access, PlanAllowances plans, CancellationToken ct) =>
        SetStatusAsync(tenantId, true, body.Reason, http, store, access, plans, ct);

    private static Task<IResult> ReactivateAsync(Guid tenantId, HttpContext http, TenantAdminStore store, TenantAccess access,
        PlanAllowances plans, CancellationToken ct) => SetStatusAsync(tenantId, false, null, http, store, access, plans, ct);

    private static async Task<IResult> SetStatusAsync(Guid tenantId, bool suspend, string? reason, HttpContext http,
        TenantAdminStore store, TenantAccess access, PlanAllowances plans, CancellationToken ct)
    {
        var tenant = await store.SetStatusAsync(tenantId, suspend, reason, Subject(http), ct).ConfigureAwait(false)
            ?? throw ApiException.NotFound("Tenant");
        access.Invalidate(tenantId);
        return Results.Ok(ToResponse(tenant, plans));
    }

    private static string Subject(HttpContext http) => http.User.FindFirst(JwtSetup.SubjectClaim)?.Value ?? "unknown";

    private static OpsTenantResponse ToResponse(TenantRecord t, PlanAllowances plans) => new(t.Id, t.Name, t.Slug, t.Plan, t.Region,
        t.MonthlyMinutesAllowance, plans.For(t.Plan, t.MonthlyMinutesAllowance), t.HardStopAtAllowance, t.Status, t.SuspendedAt, t.WidgetKey, t.CreatedAt, t.UpdatedAt);
}
