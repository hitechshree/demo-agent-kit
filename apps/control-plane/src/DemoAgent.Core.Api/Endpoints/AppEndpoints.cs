using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Auth;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Core.Api.Services;
using DemoAgent.Shared.Secrets;
using DemoAgent.Shared.Tenancy;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Endpoints;

internal sealed record AppRequest(
    string Name, string BaseUrl, string[] UrlAllowlist, string LoginMethod, string? ResetMethod, string? ResetHookUrl,
    int? ZoomPercent, int? ViewportWidth, int? ViewportHeight);

internal sealed record AppResponse(
    Guid Id, string Name, string BaseUrl, string[] UrlAllowlist, string LoginMethod, string ResetMethod,
    string? ResetHookUrl, int ZoomPercent, int ViewportWidth, int ViewportHeight, string Status, bool HasCredentials,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>Password login, or the test user of an SSO login. Stored in the secret store, never returned.</summary>
internal sealed record CredentialsRequest(string Username, string Password, string? TotpSecret);

internal sealed class AppRequestValidator : AbstractValidator<AppRequest>
{
    private static readonly string[] LoginMethods = ["password", "sso_okta", "sso_azure_ad", "sso_google", "none"];
    private static readonly string[] ResetMethods = ["none", "http_hook", "playbook"];
    private static readonly int[] Zooms = [90, 100, 110, 125, 150];

    public AppRequestValidator(UrlPolicy urls)
    {
        RuleLevelCascadeMode = CascadeMode.Stop;
        var scheme = urls.AllowPrivate ? "an http(s) URL" : "a public https URL";
        RuleFor(r => r.Name).NotEmpty().MaximumLength(120);
        RuleFor(r => r.BaseUrl).NotEmpty().MaximumLength(2000).Must(urls.IsAllowed).WithMessage($"base_url must be {scheme}.");
        RuleFor(r => r.UrlAllowlist).NotEmpty().Must(l => l.Length <= 50);
        RuleForEach(r => r.UrlAllowlist).NotEmpty().MaximumLength(500).Must(urls.IsAllowedGlob)
            .WithMessage($"Allowlist entries are URL globs for {scheme} host, optionally starting with *.");
        RuleFor(r => r.LoginMethod).Must(LoginMethods.Contains).WithMessage("Unknown login_method.");
        RuleFor(r => r.ResetMethod).Must(m => m is null || ResetMethods.Contains(m)).WithMessage("Unknown reset_method.");
        RuleFor(r => r.ResetHookUrl).NotEmpty().Must(urls.IsAllowed)
            .When(r => r.ResetMethod == "http_hook").WithMessage($"reset_hook_url is required for http_hook and must be {scheme}.");
        RuleFor(r => r.ZoomPercent).Must(z => z is null || Zooms.Contains(z.Value)).WithMessage("zoom_percent must be 90, 100, 110, 125 or 150.");
        RuleFor(r => r.ViewportWidth).InclusiveBetween(800, 2560);
        RuleFor(r => r.ViewportHeight).InclusiveBetween(600, 1600);
    }
}

internal sealed class CredentialsRequestValidator : AbstractValidator<CredentialsRequest>
{
    public CredentialsRequestValidator()
    {
        RuleLevelCascadeMode = CascadeMode.Stop;
        RuleFor(r => r.Username).NotEmpty().MaximumLength(320);
        RuleFor(r => r.Password).NotEmpty().MaximumLength(1024);
        RuleFor(r => r.TotpSecret).MaximumLength(128);
    }
}

/// <summary>/v1/apps, credentials and login test (03-api.md section 4.2). Reads: viewer; writes: admin.</summary>
internal static class AppEndpoints
{
    public static RouteGroupBuilder MapApps(this RouteGroupBuilder v1)
    {
        var group = v1.MapGroup("/apps").WithTags("Target apps");
        group.MapGet("", ListAsync).RequireAuthorization(Roles.Viewer);
        group.MapGet("/{id:guid}", GetAsync).RequireAuthorization(Roles.Viewer);
        group.MapPost("", CreateAsync).RequireAuthorization(Roles.Admin).AddEndpointFilter<ValidationFilter<AppRequest>>();
        group.MapPut("/{id:guid}", UpdateAsync).RequireAuthorization(Roles.Admin).AddEndpointFilter<ValidationFilter<AppRequest>>();
        group.MapPut("/{id:guid}/credentials", SetCredentialsAsync).RequireAuthorization(Roles.Admin)
            .AddEndpointFilter<ValidationFilter<CredentialsRequest>>();
        group.MapPost("/{id:guid}/test-login", TestLoginAsync).RequireAuthorization(Roles.Admin);
        return group;
    }

    /// <summary>The app, or 404 (also for another tenant's app: RLS hides it).</summary>
    public static async Task<TargetApp> FindAppAsync(DemoAgentDb db, Guid id, CancellationToken ct, bool tracked = false)
    {
        var query = tracked ? db.TargetApps : db.TargetApps.AsNoTracking();
        return await query.FirstOrDefaultAsync(a => a.Id == id, ct).ConfigureAwait(false)
            ?? throw ApiException.NotFound("Target app");
    }

    private static async Task<IResult> ListAsync(DemoAgentDb db, ISecretStore secrets, CancellationToken ct)
    {
        var apps = await db.TargetApps.AsNoTracking().OrderBy(a => a.CreatedAt).ToListAsync(ct).ConfigureAwait(false);
        var result = new List<AppResponse>(apps.Count);
        foreach (var app in apps)
        {
            result.Add(await ToResponseAsync(app, secrets, ct).ConfigureAwait(false));
        }

        return Results.Ok(result);
    }

    private static async Task<IResult> GetAsync(Guid id, DemoAgentDb db, ISecretStore secrets, CancellationToken ct) =>
        Results.Ok(await ToResponseAsync(await FindAppAsync(db, id, ct).ConfigureAwait(false), secrets, ct).ConfigureAwait(false));

    private static async Task<IResult> CreateAsync(AppRequest body, DemoAgentDb db, ITenantContext tenant,
        ISecretStore secrets, AppEgressSync egress, CancellationToken ct)
    {
        var tenantId = tenant.Require();
        var id = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;
        var app = ToEntity(body, new TargetApp
        {
            Id = id, TenantId = tenantId, Name = body.Name, BaseUrl = body.BaseUrl, UrlAllowlist = body.UrlAllowlist,
            LoginMethod = body.LoginMethod, CredentialRef = $"tenant/{tenantId}/app/{id}/login", CreatedAt = now,
        });
        db.TargetApps.Add(app);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await egress.PublishAsync(app, ct).ConfigureAwait(false);
        return Results.Created($"/v1/apps/{id}", await ToResponseAsync(app, secrets, ct).ConfigureAwait(false));
    }

    private static async Task<IResult> UpdateAsync(Guid id, AppRequest body, DemoAgentDb db, ISecretStore secrets,
        AppEgressSync egress, CancellationToken ct)
    {
        var existing = await FindAppAsync(db, id, ct, tracked: true).ConfigureAwait(false);
        var updated = ToEntity(body, existing);
        db.Entry(existing).CurrentValues.SetValues(updated);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await egress.PublishAsync(updated, ct).ConfigureAwait(false);
        return Results.Ok(await ToResponseAsync(updated, secrets, ct).ConfigureAwait(false));
    }

    private static async Task<IResult> SetCredentialsAsync(Guid id, CredentialsRequest body, HttpContext http,
        DemoAgentDb db, ISecretStore secrets, CancellationToken ct)
    {
        var app = await FindAppAsync(db, id, ct).ConfigureAwait(false);
        var secret = new Dictionary<string, string> { ["username"] = body.Username, ["password"] = body.Password };
        if (!string.IsNullOrEmpty(body.TotpSecret))
        {
            secret["totp_secret"] = body.TotpSecret;
        }

        await secrets.SetAsync(app.CredentialRef, secret, ct).ConfigureAwait(false);
        await http.AuditAsync(db, app.TenantId, "app.credentials.set", "target_app", app.Id, null, null, ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> TestLoginAsync(Guid id, DemoAgentDb db, IAgentJobs jobs, CancellationToken ct)
    {
        var app = await FindAppAsync(db, id, ct).ConfigureAwait(false);
        return Results.Ok(await jobs.TestLoginAsync(app, ct).ConfigureAwait(false));
    }

    private static TargetApp ToEntity(AppRequest r, TargetApp current) => new()
    {
        Id = current.Id,
        TenantId = current.TenantId,
        Name = r.Name,
        BaseUrl = r.BaseUrl,
        UrlAllowlist = r.UrlAllowlist,
        LoginMethod = r.LoginMethod,
        CredentialRef = current.CredentialRef,
        LoginScript = current.LoginScript,
        ResetMethod = r.ResetMethod ?? "none",
        ResetHookUrl = r.ResetMethod == "http_hook" ? r.ResetHookUrl : null,
        ResetPlaybookId = current.ResetPlaybookId,
        ZoomPercent = r.ZoomPercent ?? 100,
        ViewportWidth = r.ViewportWidth ?? 1280,
        ViewportHeight = r.ViewportHeight ?? 800,
        Status = current.Status,
        CreatedAt = current.CreatedAt,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private static async Task<AppResponse> ToResponseAsync(TargetApp a, ISecretStore secrets, CancellationToken ct)
    {
        var hasCredentials = await secrets.GetAsync(a.CredentialRef, ct).ConfigureAwait(false) is not null;
        return new AppResponse(a.Id, a.Name, a.BaseUrl, a.UrlAllowlist, a.LoginMethod, a.ResetMethod, a.ResetHookUrl,
            a.ZoomPercent, a.ViewportWidth, a.ViewportHeight, a.Status, hasCredentials, a.CreatedAt, a.UpdatedAt);
    }
}
