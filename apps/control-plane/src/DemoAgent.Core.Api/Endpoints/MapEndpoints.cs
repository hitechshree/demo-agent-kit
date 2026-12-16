using DemoAgent.Shared.Http;
using System.Security.Cryptography;
using System.Text.Json;
using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Auth;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Shared.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Endpoints;

/// <summary>
/// Product map versions (03-api.md section 4.2). Only drafts change. Import and export are in MapImportEndpoints. PUT needs <c>If-Match</c> with the ETag of the
/// current draft, or <c>If-None-Match: *</c> to create the next draft version. Publish is admin+ and archives the
/// previously published version.
/// </summary>
internal static class MapEndpoints
{
    public static RouteGroupBuilder MapProductMaps(this RouteGroupBuilder v1)
    {
        var group = v1.MapGroup("/apps/{appId:guid}/maps").WithTags("Product maps");
        group.MapGet("", ListAsync).RequireAuthorization(Roles.Viewer);
        group.MapGet("/{version:int}", GetAsync).RequireAuthorization(Roles.Viewer);
        group.MapPut("/{version:int}", PutAsync).RequireAuthorization(Roles.Editor)
            .AddEndpointFilter<ValidationFilter<MapRequest>>();
        group.MapPost("/{version:int}/publish", PublishAsync).RequireAuthorization(Roles.Admin);
        return group;
    }

    private static async Task<IResult> ListAsync(Guid appId, DemoAgentDb db, CancellationToken ct)
    {
        await AppEndpoints.FindAppAsync(db, appId, ct).ConfigureAwait(false);
        var maps = await db.ProductMaps.AsNoTracking().Where(m => m.AppId == appId).OrderByDescending(m => m.Version)
            .Select(m => new MapSummary(m.Id, m.Version, m.Status, m.Source, m.Notes, m.CreatedAt, m.PublishedAt))
            .ToListAsync(ct).ConfigureAwait(false);
        return Results.Ok(maps);
    }

    private static async Task<IResult> GetAsync(Guid appId, int version, HttpContext http, DemoAgentDb db, CancellationToken ct)
    {
        var map = await FindMapAsync(db, appId, version, ct).ConfigureAwait(false);
        return WithETag(http, await LoadAsync(db, map, ct).ConfigureAwait(false));
    }

    private static async Task<IResult> PutAsync(Guid appId, int version, MapRequest body, HttpContext http,
        DemoAgentDb db, ITenantContext tenant, CancellationToken ct)
    {
        var app = await AppEndpoints.FindAppAsync(db, appId, ct).ConfigureAwait(false);
        var ifMatch = http.Request.Headers.IfMatch.ToString();
        var createOnly = http.Request.Headers.IfNoneMatch.ToString() == "*";
        var map = await db.ProductMaps.FirstOrDefaultAsync(m => m.AppId == appId && m.Version == version, ct)
            .ConfigureAwait(false);
        if (map is null)
        {
            if (!createOnly)
            {
                throw ApiException.NotFound("Map version");
            }

            var latest = await db.ProductMaps.Where(m => m.AppId == appId).MaxAsync(m => (int?)m.Version, ct).ConfigureAwait(false) ?? 0;
            if (version != latest + 1)
            {
                throw ApiException.Conflict($"The next map version is {latest + 1}.");
            }

            map = await CreateDraftAsync(http, db, app, tenant.Require(), version, "manual", body, ct).ConfigureAwait(false);
            return WithETag(http, await LoadAsync(db, map, ct).ConfigureAwait(false), StatusCodes.Status201Created);
        }

        if (createOnly)
        {
            throw ApiException.Conflict("This map version already exists.");
        }

        if (string.IsNullOrEmpty(ifMatch))
        {
            throw ApiException.Validation("If-Match", "If-Match with the map's ETag is required.");
        }

        await ReplaceContentAsync(db, map, body, ifMatch, ct).ConfigureAwait(false);
        map = await FindMapAsync(db, appId, version, ct).ConfigureAwait(false);
        return WithETag(http, await LoadAsync(db, map, ct).ConfigureAwait(false));
    }

    private static async Task<IResult> PublishAsync(Guid appId, int version, HttpContext http, DemoAgentDb db,
        CancellationToken ct)
    {
        var app = await AppEndpoints.FindAppAsync(db, appId, ct, tracked: true).ConfigureAwait(false);
        var map = await FindMapAsync(db, appId, version, ct, tracked: true).ConfigureAwait(false);
        if (map.Status != "draft")
        {
            throw ApiException.Conflict("Only a draft map can be published.");
        }

        var content = await LoadAsync(db, map, ct).ConfigureAwait(false);
        var playbooks = await db.Playbooks.AsNoTracking().Where(p => p.AppId == appId && p.Status == "published")
            .ToListAsync(ct).ConfigureAwait(false);
        var problems = MapPublishRules.Check(content, playbooks);
        if (problems.Count > 0)
        {
            throw new ApiException(ErrorCodes.ValidationFailed, 400, "Map cannot be published", null, problems);
        }

        var now = DateTimeOffset.UtcNow;
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (tx.ConfigureAwait(false))
            {
                await db.ProductMaps.Where(m => m.AppId == appId && m.Status == "published")
                    .ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, "archived"), ct).ConfigureAwait(false);
                db.Entry(map).CurrentValues.SetValues(Copy(map, "published", now));
                if (app.Status == "draft")
                {
                    db.Entry(app).Property(a => a.Status).CurrentValue = "ready";
                }

                await http.AuditAsync(db, map.TenantId, "map.publish", "product_map", map.Id, null,
                    new { app_id = appId, version }, ct).ConfigureAwait(false);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
            }
        }).ConfigureAwait(false);
        return WithETag(http, await LoadAsync(db, map, ct).ConfigureAwait(false));
    }

    internal static async Task<ProductMap> FindMapAsync(DemoAgentDb db, Guid appId, int version, CancellationToken ct,
        bool tracked = false)
    {
        var query = tracked ? db.ProductMaps : db.ProductMaps.AsNoTracking();
        return await query.FirstOrDefaultAsync(m => m.AppId == appId && m.Version == version, ct).ConfigureAwait(false)
            ?? throw ApiException.NotFound("Map version");
    }

    internal static async Task<MapResponse> LoadAsync(DemoAgentDb db, ProductMap map, CancellationToken ct)
    {
        var pages = await db.MapPages.AsNoTracking().Where(p => p.MapId == map.Id).OrderBy(p => p.PageKey)
            .ToListAsync(ct).ConfigureAwait(false);
        var features = await db.Features.AsNoTracking().Where(f => f.MapId == map.Id).OrderBy(f => f.Priority)
            .ThenBy(f => f.Name).ThenBy(f => f.Id).ToListAsync(ct).ConfigureAwait(false);
        var rules = await db.ForbiddenRules.AsNoTracking().Where(r => r.AppId == map.AppId).OrderBy(r => r.CreatedAt)
            .ToListAsync(ct).ConfigureAwait(false);
        return new MapResponse(map.Id, map.AppId, map.Version, map.Status, map.Source, map.Notes, map.CreatedAt,
            map.PublishedAt,
            pages.Select(p => new MapPageDto(p.PageKey, p.UrlPattern, p.Title, p.Purpose, Json.El(p.ReachSteps),
                Json.El(p.KeyElements), p.ScreenshotRef)).ToList(),
            features.Select(f => new FeatureDto(f.Name, f.Description, f.TalkingPoints, f.PageKeys, f.Audiences, f.Priority)).ToList(),
            rules.Select(ForbiddenRuleEndpoints.ToDto).ToList());
    }

    /// <summary>Strong ETag over the map's content (pages, features, notes, status), not its rules.</summary>
    internal static string ETagOf(MapResponse map)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { map.Version, map.Status, map.Notes, map.Pages, map.Features });
        return "\"" + Convert.ToHexStringLower(SHA256.HashData(bytes))[..32] + "\"";
    }

    /// <summary>If-Match per RFC 9110: <c>*</c>, a list, and weak tags (a compressing proxy may add <c>W/</c>).</summary>
    internal static bool ETagMatches(string ifMatch, string etag) =>
        ifMatch.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Any(tag => tag == "*" || (tag.StartsWith("W/", StringComparison.Ordinal) ? tag[2..] : tag) == etag);

    private static IResult WithETag(HttpContext http, MapResponse map, int status = StatusCodes.Status200OK)
    {
        http.Response.Headers.ETag = ETagOf(map);
        return status == StatusCodes.Status201Created
            ? Results.Created($"/v1/apps/{map.AppId}/maps/{map.Version}", map)
            : Results.Ok(map);
    }

    private static async Task<ProductMap> CreateDraftAsync(HttpContext http, DemoAgentDb db, TargetApp app, Guid tenantId,
        int version, string source, MapRequest body, CancellationToken ct)
    {
        // Map-level fields of the import format (login hints, summary, sample data) are not in the PUT body: a new
        // draft carries them over from the latest version (ADR 0021).
        var previous = await db.ProductMaps.AsNoTracking().Where(m => m.AppId == app.Id).OrderByDescending(m => m.Version)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var map = new ProductMap
        {
            Id = Guid.CreateVersion7(), TenantId = tenantId, AppId = app.Id, Version = version, Status = "draft",
            Source = source, Notes = body.Notes, CreatedBy = await http.CurrentUserIdAsync(db, ct).ConfigureAwait(false),
            CreatedAt = DateTimeOffset.UtcNow, AppSummary = previous?.AppSummary, LoginUrlGlobs = previous?.LoginUrlGlobs ?? [],
            HomeMarker = previous?.HomeMarker,
            SampleData = previous is null ? JsonDocument.Parse("{}") : JsonDocument.Parse(previous.SampleData.RootElement.GetRawText()),
        };
        await ReplaceContentAsync(db, map, body, null, ct).ConfigureAwait(false);
        return map;
    }

    /// <summary>
    /// Writes a map's content in one transaction. With <paramref name="ifMatch"/> (an existing map) the row is locked
    /// first and its status and ETag are checked under the lock, so two editors with the same ETag cannot both win and a
    /// map published meanwhile is not rewritten. Without it (a new map) the map row is inserted in the same transaction.
    /// </summary>
    private static async Task ReplaceContentAsync(DemoAgentDb db, ProductMap map, MapRequest body, string? ifMatch,
        CancellationToken ct)
    {
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (tx.ConfigureAwait(false))
            {
                if (ifMatch is null)
                {
                    db.ProductMaps.Add(map);
                    await db.SaveChangesAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    var locked = await db.ProductMaps.FromSql($"SELECT * FROM core.product_maps WHERE id = {map.Id} FOR UPDATE")
                        .AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
                    if (locked.Status != "draft")
                    {
                        throw ApiException.Conflict("Only draft maps can be changed.");
                    }

                    if (!ETagMatches(ifMatch, ETagOf(await LoadAsync(db, locked, ct).ConfigureAwait(false))))
                    {
                        throw ApiException.Conflict("The map changed since it was read; reload and retry.");
                    }

                    var tracked = db.ProductMaps.Local.FirstOrDefault(m => m.Id == map.Id) ?? db.ProductMaps.Attach(locked).Entity;
                    var notes = db.Entry(tracked).Property(m => m.Notes);
                    notes.OriginalValue = locked.Notes;
                    notes.CurrentValue = body.Notes;
                    notes.IsModified = !string.Equals(locked.Notes, body.Notes, StringComparison.Ordinal);
                }

                await MergeContentAsync(db, map, body, ct).ConfigureAwait(false);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
            }
        }).ConfigureAwait(false);
        db.ChangeTracker.Clear();
    }

    /// <summary>
    /// Pages are matched by page_key and features by name: matches are updated in place, new ones added, the rest
    /// removed. Tracked changes (not bulk deletes) let the audit interceptor summarise them (ADR 0045), and no insert can
    /// collide with a row deleted in the same save on the (map_id, page_key) or (map_id, name) unique keys.
    /// </summary>
    private static async Task MergeContentAsync(DemoAgentDb db, ProductMap map, MapRequest body, CancellationToken ct)
    {
        var pages = await db.MapPages.Where(p => p.MapId == map.Id).ToDictionaryAsync(p => p.PageKey, StringComparer.Ordinal, ct)
            .ConfigureAwait(false);
        foreach (var dto in body.Pages)
        {
            if (pages.Remove(dto.PageKey, out var existing))
            {
                db.Entry(existing).CurrentValues.SetValues(ToPage(map, dto, existing.Id));
            }
            else
            {
                db.MapPages.Add(ToPage(map, dto, Guid.CreateVersion7()));
            }
        }

        db.MapPages.RemoveRange(pages.Values);
        var features = await db.Features.Where(f => f.MapId == map.Id).ToDictionaryAsync(f => f.Name, StringComparer.Ordinal, ct)
            .ConfigureAwait(false);
        foreach (var dto in body.Features)
        {
            if (features.Remove(dto.Name, out var existing))
            {
                db.Entry(existing).CurrentValues.SetValues(ToFeature(map, dto, existing.Id));
            }
            else
            {
                db.Features.Add(ToFeature(map, dto, Guid.CreateVersion7()));
            }
        }

        db.Features.RemoveRange(features.Values);
    }

    private static MapPage ToPage(ProductMap map, MapPageDto p, Guid id) => new()
    {
        Id = id, TenantId = map.TenantId, MapId = map.Id, PageKey = p.PageKey, UrlPattern = p.UrlPattern,
        Title = p.Title, Purpose = p.Purpose, ScreenshotRef = p.ScreenshotRef,
        ReachSteps = p.ReachSteps is { } r ? Json.Doc(r) : JsonDocument.Parse("[]"),
        KeyElements = p.KeyElements is { } k ? Json.Doc(k) : JsonDocument.Parse("[]"),
    };

    private static Feature ToFeature(ProductMap map, FeatureDto f, Guid id) => new()
    {
        Id = id, TenantId = map.TenantId, MapId = map.Id, Name = f.Name, Description = f.Description,
        TalkingPoints = f.TalkingPoints ?? [], PageKeys = f.PageKeys, Audiences = f.Audiences ?? [], Priority = f.Priority ?? 3,
    };

    private static ProductMap Copy(ProductMap m, string status, DateTimeOffset publishedAt) => new()
    {
        Id = m.Id, TenantId = m.TenantId, AppId = m.AppId, Version = m.Version, Status = status, Source = m.Source,
        Notes = m.Notes, CreatedBy = m.CreatedBy, CreatedAt = m.CreatedAt, PublishedAt = publishedAt,
        AppSummary = m.AppSummary, LoginUrlGlobs = m.LoginUrlGlobs, HomeMarker = m.HomeMarker, SampleData = m.SampleData,
    };
}
