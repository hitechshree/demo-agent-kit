using DemoAgent.Shared.Http;
using System.Text.Json;
using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Auth;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Core.Api.Services;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Endpoints;

internal sealed record PlaybookRequest(
    string Intent, string[] TriggerPhrases, JsonElement Steps, JsonElement? ParamsSchema, JsonElement SuccessCheck);

internal sealed record PlaybookResponse(
    Guid Id, Guid AppId, string? Key, string Intent, string[] TriggerPhrases, JsonElement Steps, JsonElement? ParamsSchema,
    JsonElement SuccessCheck, string Status, int Version, int Runs, int Successes, DateTimeOffset UpdatedAt);

internal sealed class PlaybookRequestValidator : AbstractValidator<PlaybookRequest>
{
    public PlaybookRequestValidator()
    {
        RuleLevelCascadeMode = CascadeMode.Stop;
        RuleFor(r => r.Intent).NotEmpty().MaximumLength(200);
        RuleFor(r => r.TriggerPhrases).NotEmpty().Must(t => t.Length <= 50);
        RuleForEach(r => r.TriggerPhrases).NotEmpty().MaximumLength(200);
        RuleFor(r => r.Steps).Must(s => PlaybookSteps.Problem(s) is null).WithMessage(r => PlaybookSteps.Problem(r.Steps) ?? "");
        RuleFor(r => r.SuccessCheck).Must(Json.IsObject).WithMessage("success_check must be an object.");
        RuleFor(r => r.ParamsSchema).Must(p => p is null || Json.IsObject(p.Value)).WithMessage("params_schema must be an object.");
    }
}

/// <summary>
/// Playbook steps are typed tool calls (hard rule 1): <c>{ tool, args, narration?, expect? }</c> with a known tool and
/// no selector, XPath, script or coordinate anywhere.
/// </summary>
internal static class PlaybookSteps
{
    public const int MaxSteps = 40;

    /// <summary>Browser tools a step may call (packages/contracts/schemas/tools).</summary>
    private static readonly HashSet<string> Tools = new(StringComparer.Ordinal)
    {
        "navigate", "click", "type_text", "select_option", "scroll", "hover", "highlight", "wait", "observe",
    };

    private static readonly string[] BannedKeys = ["selector", "css", "xpath", "script", "javascript", "js", "coordinates", "xy"];

    public static string? Problem(JsonElement steps)
    {
        if (steps.ValueKind != JsonValueKind.Array || steps.GetArrayLength() is 0 or > MaxSteps)
        {
            return $"steps must be an array of 1 to {MaxSteps} steps.";
        }

        var index = 0;
        foreach (var step in steps.EnumerateArray())
        {
            if (step.ValueKind != JsonValueKind.Object || !step.TryGetProperty("tool", out var tool)
                || tool.ValueKind != JsonValueKind.String || !Tools.Contains(tool.GetString()!))
            {
                return $"steps[{index}].tool must be one of the typed tools.";
            }

            if (!step.TryGetProperty("args", out var args) || args.ValueKind != JsonValueKind.Object)
            {
                return $"steps[{index}].args must be an object.";
            }

            if (ContainsBannedKey(step))
            {
                return $"steps[{index}] must target elements by role and name, never selectors, scripts or coordinates.";
            }

            index++;
        }

        return null;
    }

    internal static bool ContainsBannedKey(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().Any(p =>
            BannedKeys.Contains(p.Name, StringComparer.OrdinalIgnoreCase) || ContainsBannedKey(p.Value)),
        JsonValueKind.Array => element.EnumerateArray().Any(ContainsBannedKey),
        _ => false,
    };
}

/// <summary>CRUD /v1/apps/{id}/playbooks, publish (admin) and test (03-api.md 4.2). Edits return a playbook to draft.</summary>
internal static class PlaybookEndpoints
{
    public static RouteGroupBuilder MapPlaybooks(this RouteGroupBuilder v1)
    {
        var group = v1.MapGroup("/apps/{appId:guid}/playbooks").WithTags("Playbooks");
        group.MapGet("", ListAsync).RequireAuthorization(Roles.Viewer);
        group.MapGet("/{id:guid}", GetAsync).RequireAuthorization(Roles.Viewer);
        group.MapPost("", CreateAsync).RequireAuthorization(Roles.Editor).AddEndpointFilter<ValidationFilter<PlaybookRequest>>();
        group.MapPut("/{id:guid}", UpdateAsync).RequireAuthorization(Roles.Editor)
            .AddEndpointFilter<ValidationFilter<PlaybookRequest>>();
        group.MapDelete("/{id:guid}", DeleteAsync).RequireAuthorization(Roles.Editor);
        group.MapPost("/{id:guid}/publish", PublishAsync).RequireAuthorization(Roles.Admin);
        group.MapPost("/{id:guid}/test", TestAsync).RequireAuthorization(Roles.Editor);
        return group;
    }

    private static async Task<IResult> ListAsync(Guid appId, DemoAgentDb db, CancellationToken ct)
    {
        await AppEndpoints.FindAppAsync(db, appId, ct).ConfigureAwait(false);
        var playbooks = await db.Playbooks.AsNoTracking().Where(p => p.AppId == appId).OrderBy(p => p.Intent)
            .ToListAsync(ct).ConfigureAwait(false);
        return Results.Ok(playbooks.Select(ToResponse));
    }

    private static async Task<IResult> GetAsync(Guid appId, Guid id, DemoAgentDb db, CancellationToken ct) =>
        Results.Ok(ToResponse(await FindAsync(db, appId, id, ct).ConfigureAwait(false)));

    private static async Task<IResult> CreateAsync(Guid appId, PlaybookRequest body, DemoAgentDb db, CancellationToken ct)
    {
        var app = await AppEndpoints.FindAppAsync(db, appId, ct).ConfigureAwait(false);
        var playbook = ToEntity(body, new Playbook
        {
            Id = Guid.CreateVersion7(), TenantId = app.TenantId, AppId = appId, Intent = body.Intent, TriggerPhrases = body.TriggerPhrases,
            Steps = Json.Doc(body.Steps), SuccessCheck = Json.Doc(body.SuccessCheck), Status = "draft", Version = 1,
        });
        db.Playbooks.Add(playbook);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return Results.Created($"/v1/apps/{appId}/playbooks/{playbook.Id}", ToResponse(playbook));
    }

    private static async Task<IResult> UpdateAsync(Guid appId, Guid id, PlaybookRequest body, DemoAgentDb db, CancellationToken ct)
    {
        var existing = await FindAsync(db, appId, id, ct, tracked: true).ConfigureAwait(false);
        var updated = ToEntity(body, existing);
        db.Entry(existing).CurrentValues.SetValues(updated);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return Results.Ok(ToResponse(updated));
    }

    private static async Task<IResult> DeleteAsync(Guid appId, Guid id, DemoAgentDb db, CancellationToken ct)
    {
        db.Playbooks.Remove(await FindAsync(db, appId, id, ct, tracked: true).ConfigureAwait(false));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> PublishAsync(Guid appId, Guid id, HttpContext http, DemoAgentDb db, CancellationToken ct)
    {
        var playbook = await FindAsync(db, appId, id, ct, tracked: true).ConfigureAwait(false);
        var published = await db.ProductMaps.AsNoTracking().FirstOrDefaultAsync(m => m.AppId == appId && m.Status == "published", ct)
            .ConfigureAwait(false)
            ?? throw new ApiException(ErrorCodes.AppNotReady, 409, "App not ready", "The app has no published map.");
        var keys = await db.MapPages.Where(p => p.MapId == published.Id).Select(p => p.PageKey).ToListAsync(ct).ConfigureAwait(false);
        var missing = MapPublishRules.PageKeysOf(playbook.Steps.RootElement).Where(k => !keys.Contains(k)).Distinct().ToArray();
        if (missing.Length > 0)
        {
            throw ApiException.Validation("steps", $"Unknown page_key in the published map: {string.Join(", ", missing)}.");
        }

        db.Entry(playbook).Property(p => p.Status).CurrentValue = "published";
        db.Entry(playbook).Property(p => p.UpdatedAt).CurrentValue = DateTimeOffset.UtcNow;
        await http.AuditAsync(db, playbook.TenantId, "playbook.publish", "playbook", id, null,
            new { playbook.Version }, ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return Results.Ok(ToResponse(playbook));
    }

    /// <summary>Queues one run of the playbook in a worker (ADR 0041): 202, poll <c>GET /v1/jobs/{id}</c>; 503 without a worker.</summary>
    private static async Task<IResult> TestAsync(Guid appId, Guid id, HttpContext http, DemoAgentDb db, Jobs.TestJobs jobs,
        CancellationToken ct)
    {
        var playbook = await FindAsync(db, appId, id, ct).ConfigureAwait(false);
        var started = await jobs.TestPlaybookAsync(playbook, await http.CurrentUserIdAsync(db, ct).ConfigureAwait(false), ct)
            .ConfigureAwait(false);
        return Results.Accepted($"/v1/jobs/{started.JobId}", started);
    }

    private static async Task<Playbook> FindAsync(DemoAgentDb db, Guid appId, Guid id, CancellationToken ct, bool tracked = false)
    {
        var query = tracked ? db.Playbooks : db.Playbooks.AsNoTracking();
        return await query.FirstOrDefaultAsync(p => p.Id == id && p.AppId == appId, ct).ConfigureAwait(false)
            ?? throw ApiException.NotFound("Playbook");
    }

    /// <summary>Applies an edit; a changed published playbook becomes a new draft version.</summary>
    private static Playbook ToEntity(PlaybookRequest r, Playbook current) => new()
    {
        Id = current.Id,
        TenantId = current.TenantId,
        AppId = current.AppId,
        Key = current.Key,
        Intent = r.Intent,
        TriggerPhrases = r.TriggerPhrases,
        IntentEmbedding = null,
        Steps = Json.Doc(r.Steps),
        ParamsSchema = Json.DocOrNull(r.ParamsSchema),
        SuccessCheck = Json.Doc(r.SuccessCheck),
        Status = "draft",
        Version = current.Status == "published" ? current.Version + 1 : current.Version,
        Runs = current.Runs,
        Successes = current.Successes,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private static PlaybookResponse ToResponse(Playbook p) => new(
        p.Id, p.AppId, p.Key, p.Intent, p.TriggerPhrases, Json.El(p.Steps), Json.ElOrNull(p.ParamsSchema), Json.El(p.SuccessCheck),
        p.Status, p.Version, p.Runs, p.Successes, p.UpdatedAt);
}
