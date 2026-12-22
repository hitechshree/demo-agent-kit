using System.Text.Json;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Maps;

/// <summary>
/// Builds the import document (format v1) for one map version: its pages, features and map-level fields, plus the
/// app's forbidden rules and playbooks (both are per app, not per version). Importing the result reproduces the map.
/// </summary>
internal static class MapExporter
{
    /// <summary>The playbook's key, or a stable key derived from its id for playbooks created without one.</summary>
    public static string ExportKeyOf(Playbook playbook)
    {
        ArgumentNullException.ThrowIfNull(playbook);
        return playbook.Key ?? "playbook_" + playbook.Id.ToString("N");
    }

    public static async Task<MapImportDocument> BuildAsync(DemoAgentDb db, TargetApp app, ProductMap map, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(map);
        var pages = await db.MapPages.AsNoTracking().Where(p => p.MapId == map.Id).OrderBy(p => p.PageKey)
            .ToListAsync(ct).ConfigureAwait(false);
        var features = await db.Features.AsNoTracking().Where(f => f.MapId == map.Id).OrderBy(f => f.Priority)
            .ThenBy(f => f.Name).ToListAsync(ct).ConfigureAwait(false);
        // Rules and playbooks are sorted by content key, not by id or time, so an export is stable across apps.
        var rules = (await db.ForbiddenRules.AsNoTracking().Where(r => r.AppId == app.Id).ToListAsync(ct).ConfigureAwait(false))
            .OrderBy(r => MapImporter.RuleKey(r.Kind, r.Pattern.RootElement), StringComparer.Ordinal).ToList();
        var playbooks = (await db.Playbooks.AsNoTracking().Where(p => p.AppId == app.Id).ToListAsync(ct).ConfigureAwait(false))
            .OrderBy(ExportKeyOf, StringComparer.Ordinal).ToList();
        var login = LoginHints.Of(map, app);
        return new MapImportDocument
        {
            App = new MapImportApp(app.Name, app.BaseUrl, app.UrlAllowlist),
            Notes = map.Notes,
            AppSummary = map.AppSummary,
            LoginUrlGlobs = login.LoginUrlGlobs,
            HomeMarker = login.HomeMarker.Length == 0 ? null : login.HomeMarker,
            Pages = [.. pages.Select(ToPage)],
            Features = [.. features.Select(ToFeature)],
            ForbiddenRules = [.. rules.Select(r => new ImportForbiddenRule
            {
                Kind = r.Kind, Pattern = Api.Json.El(r.Pattern), Reason = r.Reason, Enabled = r.Enabled,
            })],
            Playbooks = [.. playbooks.Select(ToPlaybook)],
            SampleData = map.SampleData.Deserialize<Dictionary<string, string>>() ?? [],
        };
    }

    private static ImportPage ToPage(MapPage p) => new()
    {
        PageKey = p.PageKey,
        UrlPattern = p.UrlPattern,
        Title = p.Title,
        Purpose = p.Purpose,
        ReachSteps = Api.Json.El(p.ReachSteps),
        KeyElements = Api.Json.El(p.KeyElements),
        ScreenshotRef = p.ScreenshotRef,
    };

    private static ImportFeature ToFeature(Feature f) => new()
    {
        Name = f.Name,
        Description = f.Description,
        TalkingPoints = f.TalkingPoints,
        PageKeys = f.PageKeys,
        Audiences = f.Audiences,
        Priority = f.Priority,
    };

    private static ImportPlaybook ToPlaybook(Playbook p) => new()
    {
        Key = ExportKeyOf(p),
        Intent = p.Intent,
        TriggerPhrases = p.TriggerPhrases,
        Steps = Api.Json.El(p.Steps),
        ParamsSchema = Api.Json.ElOrNull(p.ParamsSchema),
        SuccessCheck = Api.Json.El(p.SuccessCheck),
    };
}
