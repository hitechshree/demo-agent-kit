using System.Text;
using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Auth;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Maps;
using DemoAgent.Shared.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Endpoints;

/// <summary>The import result: the new draft (as GET .../maps/{version}) and what the import changed.</summary>
internal sealed record MapImportResponse(MapResponse Map, MapImportReport Report);

/// <summary>
/// <c>POST /v1/apps/{id}/maps/import</c> (editor+) and <c>GET /v1/apps/{id}/maps/{version}/export</c> (viewer+) in the
/// format of docs/runbooks/product-map-format.md (ADR 0021). Import adds forbidden rules only for admins and owners.
/// </summary>
internal static class MapImportEndpoints
{
    /// <summary>Largest accepted import document.</summary>
    public const int MaxImportBytes = 2 * 1024 * 1024;

    public static RouteGroupBuilder MapProductMapImport(this RouteGroupBuilder v1)
    {
        var group = v1.MapGroup("/apps/{appId:guid}/maps").WithTags("Product maps");
        group.MapPost("/import", ImportAsync).RequireAuthorization(Roles.Editor)
            .Accepts<MapImportDocument>("application/json")
            .Produces<MapImportResponse>(StatusCodes.Status201Created);
        group.MapGet("/{version:int}/export", ExportAsync).RequireAuthorization(Roles.Viewer)
            .Produces<MapImportDocument>();
        return group;
    }

    private static async Task<IResult> ImportAsync(Guid appId, HttpContext http, DemoAgentDb db, CancellationToken ct)
    {
        var app = await AppEndpoints.FindAppAsync(db, appId, ct).ConfigureAwait(false);
        var doc = MapImporter.Parse(await ReadBodyAsync(http.Request, ct).ConfigureAwait(false), app.BaseUrl);
        var options = new MapImportOptions(
            ActorUserId: await http.CurrentUserIdAsync(db, ct).ConfigureAwait(false),
            MayAddForbiddenRules: Roles.AtLeast(Roles.Admin).Any(http.User.IsInRole));
        var importer = new MapImporter(db);
        var strategy = db.Database.CreateExecutionStrategy();
        var result = await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear(); // a retried attempt starts from nothing
            var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (tx.ConfigureAwait(false))
            {
                var applied = await importer.ApplyAsync(app, doc, options, ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return applied;
            }
        }).ConfigureAwait(false);
        db.ChangeTracker.Clear();
        var map = await MapEndpoints.LoadAsync(db, result.Map, ct).ConfigureAwait(false);
        http.Response.Headers.ETag = MapEndpoints.ETagOf(map);
        return Results.Created($"/v1/apps/{appId}/maps/{map.Version}", new MapImportResponse(map, result.Report));
    }

    private static async Task<IResult> ExportAsync(Guid appId, int version, DemoAgentDb db, CancellationToken ct)
    {
        var app = await AppEndpoints.FindAppAsync(db, appId, ct).ConfigureAwait(false);
        var map = await MapEndpoints.FindMapAsync(db, appId, version, ct).ConfigureAwait(false);
        return Results.Ok(await MapExporter.BuildAsync(db, app, map, ct).ConfigureAwait(false));
    }

    /// <summary>The body as text, refusing documents over <see cref="MaxImportBytes"/>.</summary>
    internal static async Task<string> ReadBodyAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = MaxImportBytes;
        }

        if (request.ContentLength > MaxImportBytes)
        {
            throw TooLarge();
        }

        // Grows with the body (no 2 MiB buffer per request) and stops one chunk past the cap.
        using var body = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            body.Write(chunk, 0, read);
            if (body.Length > MaxImportBytes)
            {
                throw TooLarge();
            }
        }

        return body.Length == 0
            ? throw ApiException.Validation("body", "A JSON document is required.")
            : Encoding.UTF8.GetString(body.GetBuffer(), 0, (int)body.Length);
    }

    private static ApiException TooLarge() =>
        ApiException.Validation("body", $"The import document is larger than {MaxImportBytes / (1024 * 1024)} MiB.");
}
