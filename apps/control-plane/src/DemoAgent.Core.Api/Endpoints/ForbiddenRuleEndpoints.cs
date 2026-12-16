using System.Text.Json;
using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Auth;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Core.Api.Maps;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Endpoints;

internal sealed record ForbiddenRuleRequest(string Kind, JsonElement Pattern, string Reason, bool? Enabled);

internal sealed class ForbiddenRuleRequestValidator : AbstractValidator<ForbiddenRuleRequest>
{
    private static readonly string[] Kinds = ["url", "element", "request"];

    public ForbiddenRuleRequestValidator()
    {
        RuleLevelCascadeMode = CascadeMode.Stop;
        RuleFor(r => r.Kind).Must(Kinds.Contains).WithMessage("kind must be url, element or request.");
        RuleFor(r => r.Pattern).Must(Json.IsObject).WithMessage("pattern must be an object.");
        RuleFor(r => r.Pattern).Must(p => p.EnumerateObject().Any()).When(r => Json.IsObject(r.Pattern))
            .WithMessage("pattern must not be empty.");
        // Same per-kind shape and name_regex checks as map import (ADR 0040): the worker must never get a rule it
        // cannot parse or a catastrophic pattern.
        RuleFor(r => r.Pattern).Custom((pattern, context) =>
        {
            if (MapImportRules.PatternProblem(context.InstanceToValidate.Kind, pattern) is { } problem)
            {
                context.AddFailure(problem);
            }
        }).When(r => Kinds.Contains(r.Kind) && Json.IsObject(r.Pattern) && r.Pattern.EnumerateObject().Any());
        RuleFor(r => r.Reason).NotEmpty().MaximumLength(500);
    }
}

/// <summary>CRUD /v1/apps/{id}/forbidden-rules: admin+ only, every change audit-logged (03-api.md 4.2).</summary>
internal static class ForbiddenRuleEndpoints
{
    public static RouteGroupBuilder MapForbiddenRules(this RouteGroupBuilder v1)
    {
        var group = v1.MapGroup("/apps/{appId:guid}/forbidden-rules").WithTags("Forbidden rules")
            .RequireAuthorization(Roles.Admin);
        group.MapGet("", ListAsync);
        group.MapGet("/{id:guid}", GetAsync);
        group.MapPost("", CreateAsync).AddEndpointFilter<ValidationFilter<ForbiddenRuleRequest>>();
        group.MapPut("/{id:guid}", UpdateAsync).AddEndpointFilter<ValidationFilter<ForbiddenRuleRequest>>();
        group.MapDelete("/{id:guid}", DeleteAsync);
        return group;
    }

    public static ForbiddenRuleDto ToDto(ForbiddenRule r) => new(r.Id, r.Kind, Json.El(r.Pattern), r.Reason, r.Enabled);

    private static async Task<IResult> ListAsync(Guid appId, DemoAgentDb db, CancellationToken ct)
    {
        await AppEndpoints.FindAppAsync(db, appId, ct).ConfigureAwait(false);
        var rules = await db.ForbiddenRules.AsNoTracking().Where(r => r.AppId == appId).OrderBy(r => r.CreatedAt)
            .ToListAsync(ct).ConfigureAwait(false);
        return Results.Ok(rules.Select(ToDto));
    }

    private static async Task<IResult> GetAsync(Guid appId, Guid id, DemoAgentDb db, CancellationToken ct) =>
        Results.Ok(ToDto(await FindAsync(db, appId, id, ct).ConfigureAwait(false)));

    private static async Task<IResult> CreateAsync(Guid appId, ForbiddenRuleRequest body, HttpContext http,
        DemoAgentDb db, CancellationToken ct)
    {
        var app = await AppEndpoints.FindAppAsync(db, appId, ct).ConfigureAwait(false);
        var rule = new ForbiddenRule
        {
            Id = Guid.CreateVersion7(), TenantId = app.TenantId, AppId = appId, Kind = body.Kind,
            Pattern = Json.Doc(body.Pattern), Reason = body.Reason, Enabled = body.Enabled ?? true,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.ForbiddenRules.Add(rule);
        await http.AuditAsync(db, rule.TenantId, "forbidden_rule.create", "forbidden_rule", rule.Id, null, ToDto(rule), ct)
            .ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return Results.Created($"/v1/apps/{appId}/forbidden-rules/{rule.Id}", ToDto(rule));
    }

    private static async Task<IResult> UpdateAsync(Guid appId, Guid id, ForbiddenRuleRequest body, HttpContext http,
        DemoAgentDb db, CancellationToken ct)
    {
        var existing = await FindAsync(db, appId, id, ct, tracked: true).ConfigureAwait(false);
        var before = ToDto(existing);
        var updated = new ForbiddenRule
        {
            Id = existing.Id, TenantId = existing.TenantId, AppId = existing.AppId, Kind = body.Kind,
            Pattern = Json.Doc(body.Pattern), Reason = body.Reason, Enabled = body.Enabled ?? existing.Enabled,
            CreatedAt = existing.CreatedAt,
        };
        db.Entry(existing).CurrentValues.SetValues(updated);
        await http.AuditAsync(db, existing.TenantId, "forbidden_rule.update", "forbidden_rule", id, before, ToDto(updated), ct)
            .ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return Results.Ok(ToDto(updated));
    }

    private static async Task<IResult> DeleteAsync(Guid appId, Guid id, HttpContext http, DemoAgentDb db, CancellationToken ct)
    {
        var existing = await FindAsync(db, appId, id, ct, tracked: true).ConfigureAwait(false);
        db.ForbiddenRules.Remove(existing);
        await http.AuditAsync(db, existing.TenantId, "forbidden_rule.delete", "forbidden_rule", id, ToDto(existing), null, ct)
            .ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<ForbiddenRule> FindAsync(DemoAgentDb db, Guid appId, Guid id, CancellationToken ct,
        bool tracked = false)
    {
        var query = tracked ? db.ForbiddenRules : db.ForbiddenRules.AsNoTracking();
        return await query.FirstOrDefaultAsync(r => r.Id == id && r.AppId == appId, ct).ConfigureAwait(false)
            ?? throw ApiException.NotFound("Forbidden rule");
    }
}
