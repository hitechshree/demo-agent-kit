using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Auth;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Core.Api.Users;
using DemoAgent.Shared.Auth;
using DemoAgent.Shared.Tenancy;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Endpoints;

internal sealed record InviteUserRequest(string Email, string DisplayName, string Role);

internal sealed record ChangeRoleRequest(string Role);

internal sealed record UserResponse(
    Guid Id, string Email, string DisplayName, string Role, string Status, DateTimeOffset? InvitedAt,
    DateTimeOffset? LastLoginAt, DateTimeOffset CreatedAt);

internal sealed record InvitationResponse(UserResponse User, bool EmailSent);

internal sealed class InviteUserRequestValidator : AbstractValidator<InviteUserRequest>
{
    public InviteUserRequestValidator()
    {
        RuleLevelCascadeMode = CascadeMode.Stop;
        RuleFor(r => r.Email).NotEmpty().MaximumLength(320).EmailAddress();
        RuleFor(r => r.DisplayName).NotEmpty().MaximumLength(120).Must(TenantRules.PlainText).WithMessage("display_name must be plain text.");
        RuleFor(r => r.Role).Must(Roles.IsKnown).WithMessage("role must be owner, admin, editor or viewer.");
    }
}

internal sealed class ChangeRoleRequestValidator : AbstractValidator<ChangeRoleRequest>
{
    public ChangeRoleRequestValidator() =>
        RuleFor(r => r.Role).Must(Roles.IsKnown).WithMessage("role must be owner, admin, editor or viewer.");
}

/// <summary>
/// Tenant user administration (ADR 0041, roles of 03-api.md section 1): owners invite, change roles and remove users;
/// admins list them; everyone reads <c>/v1/users/me</c>, which binds an invitation to the caller's IdP subject at first
/// sign-in. The tenant is the token's (hard rule 7, RLS). A tenant always keeps one owner. Every change is audited.
/// </summary>
internal static class UserEndpoints
{
    public static void MapUsers(this RouteGroupBuilder v1)
    {
        var group = v1.MapGroup("/users").WithTags("Users");
        group.MapGet("", ListAsync).RequireAuthorization(Roles.Admin);
        group.MapGet("/me", MeAsync).RequireAuthorization(Roles.Viewer);
        group.MapPost("/invitations", InviteAsync).RequireAuthorization(Roles.Owner)
            .AddEndpointFilter<ValidationFilter<InviteUserRequest>>();
        group.MapPut("/{id:guid}/role", ChangeRoleAsync).RequireAuthorization(Roles.Owner)
            .AddEndpointFilter<ValidationFilter<ChangeRoleRequest>>();
        group.MapDelete("/{id:guid}", RemoveAsync).RequireAuthorization(Roles.Owner);
    }

    private static async Task<IResult> ListAsync(DemoAgentDb db, CancellationToken ct)
    {
        var users = await db.Users.AsNoTracking().Where(u => u.Status != UserStatuses.Removed).OrderBy(u => u.CreatedAt)
            .ToListAsync(ct).ConfigureAwait(false);
        return Results.Ok(users.Select(ToResponse));
    }

    /// <summary>The caller's user row; an invitation for the token's email is bound to its subject on first call.</summary>
    private static async Task<IResult> MeAsync(HttpContext http, DemoAgentDb db, TenantAccess access, ITenantContext tenant,
        IConfiguration configuration, CancellationToken ct)
    {
        var subject = http.User.FindFirst(JwtSetup.SubjectClaim)?.Value;
        if (string.IsNullOrEmpty(subject))
        {
            throw ApiException.NotFound("User");
        }

        var now = DateTimeOffset.UtcNow;
        var user = await db.Users.FirstOrDefaultAsync(u => u.SsoSubject == subject, ct).ConfigureAwait(false);
        if (user is null && http.User.FindFirst("email")?.Value is { Length: > 0 } email)
        {
            user = await db.Users.FirstOrDefaultAsync(u => u.Email == email && u.SsoSubject == null
                && u.Status == UserStatuses.Invited, ct).ConfigureAwait(false);
            if (user is not null && !InvitationBinding.MayBind(http.User, InvitationBinding.RequireEmailVerified(configuration)))
            {
                throw ApiException.Forbidden("The sign-in email is not verified by the identity provider.");
            }

            if (user is not null)
            {
                db.Entry(user).Property(u => u.SsoSubject).CurrentValue = subject;
                db.Entry(user).Property(u => u.Status).CurrentValue = UserStatuses.Active;
                await http.AuditAsync(db, user.TenantId, "user.activated", "user", user.Id, null, null, ct).ConfigureAwait(false);
            }
        }

        if (user is null || user.Status == UserStatuses.Removed)
        {
            throw ApiException.NotFound("User");
        }

        db.Entry(user).Property(u => u.LastLoginAt).CurrentValue = now;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        access.Invalidate(tenant.Require());
        return Results.Ok(ToResponse(user));
    }

    private static async Task<IResult> InviteAsync(InviteUserRequest body, HttpContext http, DemoAgentDb db, ITenantContext tenant,
        InvitationMailer mailer, CancellationToken ct)
    {
        var tenantId = tenant.Require();
        var now = DateTimeOffset.UtcNow;
        var existing = await db.Users.FirstOrDefaultAsync(u => u.Email == body.Email, ct).ConfigureAwait(false);
        User user;
        if (existing is null)
        {
            user = new User
            {
                Id = Guid.CreateVersion7(), TenantId = tenantId, Email = body.Email, DisplayName = body.DisplayName, Role = body.Role,
                Status = UserStatuses.Invited, InvitedAt = now, CreatedAt = now,
            };
            db.Users.Add(user);
        }
        else if (existing.Status == UserStatuses.Removed)
        {
            // A removed user invited again starts over: new subject binding at the next sign-in.
            user = existing;
            var entry = db.Entry(existing);
            entry.Property(u => u.DisplayName).CurrentValue = body.DisplayName;
            entry.Property(u => u.Role).CurrentValue = body.Role;
            entry.Property(u => u.Status).CurrentValue = UserStatuses.Invited;
            entry.Property(u => u.SsoSubject).CurrentValue = null;
            entry.Property(u => u.InvitedAt).CurrentValue = now;
            entry.Property(u => u.RemovedAt).CurrentValue = null;
        }
        else
        {
            throw ApiException.Conflict("A user with this email already belongs to the tenant.");
        }

        await http.AuditAsync(db, tenantId, "user.invited", "user", user.Id, null, new { body.Role }, ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var tenantName = await db.Tenants.Where(t => t.Id == tenantId).Select(t => t.Name).SingleAsync(ct).ConfigureAwait(false);
        var sent = await mailer.SendAsync(body.Email, body.DisplayName, tenantName, body.Role, ct).ConfigureAwait(false);
        return Results.Created($"/v1/users/{user.Id}", new InvitationResponse(ToResponse(user), sent));
    }

    private static async Task<IResult> ChangeRoleAsync(Guid id, ChangeRoleRequest body, HttpContext http, DemoAgentDb db,
        TenantAccess access, CancellationToken ct)
    {
        var user = await ChangeAsync(id, http, db, (u, entry) =>
        {
            var demotesOwner = u.Role == Roles.Owner && body.Role != Roles.Owner;
            entry.Property(x => x.Role).CurrentValue = body.Role;
            return demotesOwner;
        }, "user.role_changed", u => new { u.Role }, () => new { body.Role }, access, ct).ConfigureAwait(false);
        return Results.Ok(ToResponse(user));
    }

    private static async Task<IResult> RemoveAsync(Guid id, HttpContext http, DemoAgentDb db, TenantAccess access, CancellationToken ct)
    {
        await ChangeAsync(id, http, db, (u, entry) =>
        {
            var removesOwner = u.Role == Roles.Owner;
            entry.Property(x => x.Status).CurrentValue = UserStatuses.Removed;
            entry.Property(x => x.RemovedAt).CurrentValue = DateTimeOffset.UtcNow;
            return removesOwner;
        }, "user.removed", u => new { u.Role, u.Status }, () => new { Status = UserStatuses.Removed }, access, ct).ConfigureAwait(false);
        return Results.NoContent();
    }

    /// <summary>
    /// Applies a change to a user under a lock on the tenant's owners, so two owners cannot demote or remove each other at
    /// once and leave the tenant without one. <paramref name="apply"/> returns whether the change takes an owner away.
    /// </summary>
    private static async Task<User> ChangeAsync(Guid id, HttpContext http, DemoAgentDb db,
        Func<User, Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<User>, bool> apply, string action,
        Func<User, object> before, Func<object> after, TenantAccess access, CancellationToken ct)
    {
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (tx.ConfigureAwait(false))
            {
                var owners = await db.Users
                    .FromSql($"SELECT * FROM core.users WHERE role = 'owner' AND status <> 'removed' FOR UPDATE")
                    .CountAsync(ct).ConfigureAwait(false);
                var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id && u.Status != UserStatuses.Removed, ct)
                    .ConfigureAwait(false) ?? throw ApiException.NotFound("User");
                var snapshot = before(user);
                if (apply(user, db.Entry(user)) && owners <= 1)
                {
                    throw ApiException.Conflict("The tenant must keep at least one owner.");
                }

                await http.AuditAsync(db, user.TenantId, action, "user", user.Id, snapshot, after(), ct).ConfigureAwait(false);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                access.Invalidate(user.TenantId);
                return user;
            }
        }).ConfigureAwait(false);
    }

    private static UserResponse ToResponse(User u) =>
        new(u.Id, u.Email, u.DisplayName, u.Role, u.Status, u.InvitedAt, u.LastLoginAt, u.CreatedAt);
}
