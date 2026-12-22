using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Auth;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Core.Api.Services;
using DemoAgent.Shared.Storage;
using DemoAgent.Shared.Tenancy;
using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Endpoints;

internal sealed record KnowledgeSourceRequest(
    Guid? AppId, string Type, string Uri, string? Title, string[]? IncludeGlobs, string[]? ExcludeGlobs, int? MaxPages);

internal sealed record KnowledgeSourceResponse(
    Guid Id, Guid? AppId, string Type, string Uri, string? Title, string[] IncludeGlobs, string[] ExcludeGlobs,
    int MaxPages, string Status, DateTimeOffset? LastIngestedAt, string? LastError, int ChunkCount);

internal sealed class KnowledgeSourceRequestValidator : AbstractValidator<KnowledgeSourceRequest>
{
    public KnowledgeSourceRequestValidator(UrlPolicy urls)
    {
        RuleLevelCascadeMode = CascadeMode.Stop;
        RuleFor(r => r.Type).Must(t => t is "url" or "sitemap").WithMessage("type must be url or sitemap; files use /v1/knowledge/upload.");
        RuleFor(r => r.Uri).NotEmpty().MaximumLength(2000).Must(urls.IsAllowed)
            .WithMessage(urls.AllowPrivate ? "uri must be an http(s) URL." : "uri must be a public https URL.");
        RuleFor(r => r.Title).MaximumLength(300);
        RuleFor(r => r.IncludeGlobs).Must(g => g is null || g.Length <= 50);
        RuleFor(r => r.ExcludeGlobs).Must(g => g is null || g.Length <= 50);
        RuleFor(r => r.MaxPages).InclusiveBetween(1, 5000);
    }
}

/// <summary>
/// CRUD /v1/knowledge-sources, ingest and file upload (03-api.md 4.3). Reads: viewer; writes: editor. Ingest and upload
/// enqueue for the Ingestion service; search is <see cref="KnowledgeSearchEndpoint"/> (ADR 0017).
/// </summary>
internal static class KnowledgeSourceEndpoints
{
    public const long MaxUploadBytes = 50L * 1024 * 1024;

    private static readonly Dictionary<string, string> UploadTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".pdf"] = "application/pdf",
        [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        [".md"] = "text/markdown",
        [".txt"] = "text/plain",
        // Scans and photos: read only when the Ingestion service runs with DOC_PARSER_PROVIDER=sarvam (ADR 0037).
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".tif"] = "image/tiff",
        [".tiff"] = "image/tiff",
    };

    public static RouteGroupBuilder MapKnowledgeSources(this RouteGroupBuilder v1)
    {
        var group = v1.MapGroup("/knowledge-sources").WithTags("Knowledge");
        group.MapGet("", ListAsync).RequireAuthorization(Roles.Viewer);
        group.MapGet("/{id:guid}", GetAsync).RequireAuthorization(Roles.Viewer);
        group.MapPost("", CreateAsync).RequireAuthorization(Roles.Editor)
            .AddEndpointFilter<ValidationFilter<KnowledgeSourceRequest>>();
        group.MapPut("/{id:guid}", UpdateAsync).RequireAuthorization(Roles.Editor)
            .AddEndpointFilter<ValidationFilter<KnowledgeSourceRequest>>();
        group.MapDelete("/{id:guid}", DeleteAsync).RequireAuthorization(Roles.Editor);
        group.MapPost("/{id:guid}/ingest", IngestAsync).RequireAuthorization(Roles.Editor);
        v1.MapPost("/knowledge/upload", UploadAsync).WithTags("Knowledge").RequireAuthorization(Roles.Editor)
            .DisableAntiforgery().WithMetadata(new RequestSizeLimitAttribute(MaxUploadBytes + (1024 * 1024)));
        return group;
    }

    private static async Task<IResult> ListAsync(DemoAgentDb db, CancellationToken ct)
    {
        var sources = await db.KnowledgeSources.AsNoTracking().OrderBy(s => s.Uri).ToListAsync(ct).ConfigureAwait(false);
        return Results.Ok(sources.Select(ToResponse));
    }

    private static async Task<IResult> GetAsync(Guid id, DemoAgentDb db, CancellationToken ct) =>
        Results.Ok(ToResponse(await FindAsync(db, id, ct).ConfigureAwait(false)));

    private static async Task<IResult> CreateAsync(KnowledgeSourceRequest body, DemoAgentDb db, ITenantContext tenant,
        CancellationToken ct)
    {
        await EnsureAppAsync(db, body.AppId, ct).ConfigureAwait(false);
        var source = ToEntity(body, Guid.CreateVersion7(), tenant.Require());
        db.KnowledgeSources.Add(source);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return Results.Created($"/v1/knowledge-sources/{source.Id}", ToResponse(source));
    }

    private static async Task<IResult> UpdateAsync(Guid id, KnowledgeSourceRequest body, DemoAgentDb db, CancellationToken ct)
    {
        var existing = await FindAsync(db, id, ct, tracked: true).ConfigureAwait(false);
        if (existing.Type == "file")
        {
            throw ApiException.Conflict("Uploaded files cannot be edited; upload a new file instead.");
        }

        await EnsureAppAsync(db, body.AppId, ct).ConfigureAwait(false);
        // Ingestion state is owned by the ingestion service; an edit keeps it.
        var updated = ToEntity(body, existing.Id, existing.TenantId, existing);
        db.Entry(existing).CurrentValues.SetValues(updated);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return Results.Ok(ToResponse(updated));
    }

    private static async Task<IResult> DeleteAsync(Guid id, DemoAgentDb db, IObjectStore objects, CancellationToken ct)
    {
        var existing = await FindAsync(db, id, ct, tracked: true).ConfigureAwait(false);
        db.KnowledgeSources.Remove(existing);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        if (existing.Type == "file")
        {
            await objects.DeleteAsync(existing.Uri, ct).ConfigureAwait(false);
        }

        return Results.NoContent();
    }

    private static async Task<IResult> IngestAsync(Guid id, HttpContext http, DemoAgentDb db, IIngestionQueue queue,
        CancellationToken ct)
    {
        var source = await FindAsync(db, id, ct).ConfigureAwait(false);
        // Mark it pending first (atomic against a running ingestion), then enqueue; jobs are idempotent per source.
        var claimed = await db.KnowledgeSources.Where(s => s.Id == id && s.Status != "ingesting")
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "pending").SetProperty(x => x.LastError, (string?)null), ct)
            .ConfigureAwait(false);
        if (claimed == 0)
        {
            throw ApiException.Conflict("The source is already being ingested.");
        }

        try
        {
            await queue.EnqueueAsync(source.TenantId, source.Id, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            await db.KnowledgeSources.Where(s => s.Id == id && s.Status == "pending")
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, source.Status), CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        // The status claim above is a bulk update the audit interceptor cannot see; record the admin action explicitly.
        await http.AuditAsync(db, source.TenantId, "knowledge_source.ingest", "knowledge_source", id, null, null, ct)
            .ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return Results.Accepted($"/v1/knowledge-sources/{id}", ToResponse(await FindAsync(db, id, ct).ConfigureAwait(false)));
    }

    private static async Task<IResult> UploadAsync(IFormFile? file, [FromForm(Name = "app_id")] Guid? appId,
        DemoAgentDb db, ITenantContext tenant, IObjectStore objects, IIngestionQueue queue, CancellationToken ct)
    {
        var tenantId = tenant.Require();
        if (file is null || file.Length == 0)
        {
            throw ApiException.Validation("file", "A non-empty file is required.");
        }

        var extension = Path.GetExtension(file.FileName);
        if (!UploadTypes.TryGetValue(extension, out var contentType))
        {
            throw ApiException.Validation("file", "Allowed types: pdf, docx, pptx, md, txt, png, jpg, tiff.");
        }

        if (file.Length > MaxUploadBytes)
        {
            throw ApiException.Validation("file", "Files are limited to 50 MB.");
        }

        await EnsureAppAsync(db, appId, ct).ConfigureAwait(false);
        var id = Guid.CreateVersion7();
        var key = $"tenant/{tenantId}/knowledge/{id}{extension.ToLowerInvariant()}";
        var stream = file.OpenReadStream();
        await using (stream.ConfigureAwait(false))
        {
            await objects.PutAsync(key, stream, contentType, ct).ConfigureAwait(false);
        }

        var title = Path.GetFileNameWithoutExtension(file.FileName);
        var source = new KnowledgeSource
        {
            Id = id, TenantId = tenantId, AppId = appId, Type = "file", Uri = key,
            Title = title.Length > 300 ? title[..300] : title, MaxPages = 1,
        };
        db.KnowledgeSources.Add(source);
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await queue.EnqueueAsync(tenantId, id, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Leave nothing behind for the client to retry over: no orphan row, no orphan file.
            if (db.Entry(source).State == EntityState.Unchanged)
            {
                db.KnowledgeSources.Remove(source);
                await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            }

            await objects.DeleteAsync(key, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        return Results.Created($"/v1/knowledge-sources/{id}", ToResponse(source));
    }

    private static async Task EnsureAppAsync(DemoAgentDb db, Guid? appId, CancellationToken ct)
    {
        if (appId is { } id && !await db.TargetApps.AnyAsync(a => a.Id == id, ct).ConfigureAwait(false))
        {
            throw ApiException.Validation("app_id", "Unknown app.");
        }
    }

    private static async Task<KnowledgeSource> FindAsync(DemoAgentDb db, Guid id, CancellationToken ct, bool tracked = false)
    {
        var query = tracked ? db.KnowledgeSources : db.KnowledgeSources.AsNoTracking();
        return await query.FirstOrDefaultAsync(s => s.Id == id, ct).ConfigureAwait(false)
            ?? throw ApiException.NotFound("Knowledge source");
    }

    private static KnowledgeSource ToEntity(KnowledgeSourceRequest r, Guid id, Guid tenantId, KnowledgeSource? existing = null) => new()
    {
        Id = id, TenantId = tenantId, AppId = r.AppId, Type = r.Type, Uri = r.Uri, Title = r.Title,
        IncludeGlobs = r.IncludeGlobs ?? [], ExcludeGlobs = r.ExcludeGlobs ?? [], MaxPages = r.MaxPages ?? 300,
        Status = existing?.Status ?? "pending", LastIngestedAt = existing?.LastIngestedAt, LastError = existing?.LastError,
        ChunkCount = existing?.ChunkCount ?? 0,
    };

    private static KnowledgeSourceResponse ToResponse(KnowledgeSource s) => new(
        s.Id, s.AppId, s.Type, s.Uri, s.Title, s.IncludeGlobs, s.ExcludeGlobs, s.MaxPages, s.Status, s.LastIngestedAt,
        s.LastError, s.ChunkCount);
}
