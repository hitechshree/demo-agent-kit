using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Auth;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Shared.Metering;
using DemoAgent.Shared.Security;
using DemoAgent.Shared.Tenancy;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Endpoints;

/// <summary>
/// The tenant settings an admin reads in Settings. Plan, quota, region and retention are read-only here (ops change
/// them); <c>monthly_minutes_allowance</c> is the effective allowance (the tenant's own, else its plan's, ADR 0027);
/// <c>widget_key</c> is the publishable key, public by design (it is in every embedding page).
/// </summary>
internal sealed record TenantSettings(
    string Name, string Slug, string Plan, string Region, int MonthlyMinutesAllowance, bool HardStopAtAllowance,
    int DataRetentionDays, bool RecordingEnabled, bool MeetingRecordingEnabled, string[] AllowedWidgetOrigins,
    string? WidgetKey, DateTimeOffset UpdatedAt);

/// <summary>The columns the app role may update on core.tenants (migration 0001 grants).</summary>
internal sealed record TenantSettingsRequest(
    string Name, string[] AllowedWidgetOrigins, bool RecordingEnabled, bool MeetingRecordingEnabled);

internal sealed class TenantSettingsRequestValidator : AbstractValidator<TenantSettingsRequest>
{
    public const int MaxOrigins = 50;

    public TenantSettingsRequestValidator(UrlPolicy urls)
    {
        RuleLevelCascadeMode = CascadeMode.Stop;
        var scheme = urls.AllowPrivate ? "an http(s) origin" : "a public https origin";
        RuleFor(r => r.Name).NotEmpty().MaximumLength(200);
        RuleFor(r => r.AllowedWidgetOrigins).NotNull().Must(o => o.Length <= MaxOrigins)
            .WithMessage($"At most {MaxOrigins} origins.");
        RuleForEach(r => r.AllowedWidgetOrigins).Must(o => IsOrigin(o, urls))
            .WithMessage($"Each entry must be {scheme} (scheme://host[:port], no path).");
    }

    /// <summary>A bare origin (no path, query, fragment or credentials) the URL policy accepts.</summary>
    public static bool IsOrigin(string? value, UrlPolicy urls)
    {
        ArgumentNullException.ThrowIfNull(urls);
        return value is { Length: > 0 and <= 300 }
            && Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && uri.GetLeftPart(UriPartial.Authority) == value.TrimEnd('/')
            && !value.EndsWith('/')
            && urls.IsAllowed(value);
    }
}

/// <summary>GET (admin+) and PUT (admin+) /v1/settings/tenant; changes are audit-logged (ADR 0033).</summary>
internal static class TenantSettingsEndpoints
{
    public static RouteGroupBuilder MapTenantSettings(this RouteGroupBuilder v1)
    {
        var group = v1.MapGroup("/settings/tenant").WithTags("Settings").RequireAuthorization(Roles.Admin);
        group.MapGet("", GetAsync);
        group.MapPut("", UpdateAsync).AddEndpointFilter<ValidationFilter<TenantSettingsRequest>>();
        return v1;
    }

    private static async Task<IResult> GetAsync(DemoAgentDb db, ITenantContext tenant, PlanAllowances plans, CancellationToken ct) =>
        Results.Ok(ToDto(await FindAsync(db, tenant.Require(), tracked: false, ct).ConfigureAwait(false), plans));

    private static async Task<IResult> UpdateAsync(TenantSettingsRequest body, HttpContext http, DemoAgentDb db,
        ITenantContext tenant, PlanAllowances plans, CancellationToken ct)
    {
        var tenantId = tenant.Require();
        var existing = await FindAsync(db, tenantId, tracked: true, ct).ConfigureAwait(false);
        var before = Editable(existing);
        var origins = body.AllowedWidgetOrigins.Select(o => o.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var entry = db.Entry(existing);
        entry.Property(t => t.Name).CurrentValue = body.Name.Trim();
        entry.Property(t => t.AllowedWidgetOrigins).CurrentValue = origins;
        entry.Property(t => t.RecordingEnabled).CurrentValue = body.RecordingEnabled;
        entry.Property(t => t.MeetingRecordingEnabled).CurrentValue = body.MeetingRecordingEnabled;
        entry.Property(t => t.UpdatedAt).CurrentValue = DateTimeOffset.UtcNow;
        await http.AuditAsync(db, tenantId, "tenant.settings.update", "tenant", tenantId, before, Editable(existing), ct)
            .ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return Results.Ok(ToDto(existing, plans));
    }

    private static async Task<Tenant> FindAsync(DemoAgentDb db, Guid tenantId, bool tracked, CancellationToken ct)
    {
        var query = tracked ? db.Tenants : db.Tenants.AsNoTracking();
        return await query.SingleOrDefaultAsync(t => t.Id == tenantId, ct).ConfigureAwait(false)
            ?? throw ApiException.NotFound("Tenant");
    }

    private static TenantSettingsRequest Editable(Tenant t) =>
        new(t.Name, t.AllowedWidgetOrigins, t.RecordingEnabled, t.MeetingRecordingEnabled);

    private static TenantSettings ToDto(Tenant t, PlanAllowances plans) => new(t.Name, t.Slug, t.Plan, t.Region,
        plans.For(t.Plan, t.MonthlyMinutesAllowance),
        t.HardStopAtAllowance, t.DataRetentionDays, t.RecordingEnabled, t.MeetingRecordingEnabled, t.AllowedWidgetOrigins,
        t.WidgetKey, t.UpdatedAt);
}
