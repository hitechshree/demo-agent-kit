using System.Text.Json;
using System.Text.Json.Nodes;
using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Shared.Http;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Maps;

/// <summary>How an import is written (the API writes drafts; the dev seed writes a published map).</summary>
internal sealed record MapImportOptions(
    string MapStatus = "draft", string PlaybookStatus = "draft", Guid? MapId = null, Guid? ActorUserId = null,
    bool MayAddForbiddenRules = false, bool Audit = true);

/// <summary>
/// Turns an import document (format v1, ADR 0021) into the next map version of an app, upserts its playbooks by key
/// and adds forbidden rules the app does not have yet. Never removes or loosens a rule: that stays with the admin-only
/// rule endpoints. The caller owns the transaction (<see cref="ApplyAsync"/> only adds and saves).
/// </summary>
internal sealed class MapImporter(DemoAgentDb db)
{
    public const string BaseUrlPlaceholder = "{base_url}";

    /// <summary>Schema check, <c>{base_url}</c> substitution, typed parse, semantic checks; 400 with every problem.</summary>
    public static MapImportDocument Parse(string json, string baseUrl)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            throw Invalid(new() { ["body"] = ["The document is not valid JSON."] });
        }

        // Substitute first, so the schema's length limits apply to the values that are stored.
        var resolved = node is null ? null : Substitute(node, baseUrl.TrimEnd('/'));
        var schemaErrors = MapImportSchema.Shared.Validate(resolved?.ToJsonString() ?? "null");
        if (schemaErrors.Count > 0)
        {
            throw Invalid(schemaErrors);
        }

        var doc = resolved!.Deserialize<MapImportDocument>(MapImportDocument.Json)
            ?? throw Invalid(new() { ["body"] = ["A JSON object is required."] });
        var problems = MapImportRules.Check(doc);
        return problems.Count > 0 ? throw Invalid(problems) : doc;
    }

    private static ApiException Invalid(Dictionary<string, string[]> errors) =>
        new(ErrorCodes.ValidationFailed, StatusCodes.Status400BadRequest, "Map import is invalid",
            $"{errors.Count} field(s) failed validation; see errors.", errors);

    /// <summary>A copy of <paramref name="node"/> with <c>{base_url}</c> replaced in every string value.</summary>
    internal static JsonNode Substitute(JsonNode node, string baseUrl) => node switch
    {
        JsonObject o => new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, p.Value is null ? null : Substitute(p.Value, baseUrl)))),
        JsonArray a => new JsonArray([.. a.Select(i => i is null ? null : Substitute(i, baseUrl))]),
        JsonValue v when v.TryGetValue<string>(out var s) => JsonValue.Create(s.Replace(BaseUrlPlaceholder, baseUrl, StringComparison.Ordinal)),
        _ => node.DeepClone(),
    };

    public async Task<(ProductMap Map, MapImportReport Report)> ApplyAsync(TargetApp app, MapImportDocument doc,
        MapImportOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(options);
        var newRules = await NewRulesAsync(app.Id, doc.ForbiddenRules, ct).ConfigureAwait(false);
        if (newRules.Count > 0 && !options.MayAddForbiddenRules)
        {
            throw ApiException.Forbidden(
                $"The import adds {newRules.Count} forbidden rule(s); only admins and owners change forbidden rules.");
        }

        var latest = await db.ProductMaps.Where(m => m.AppId == app.Id).MaxAsync(m => (int?)m.Version, ct).ConfigureAwait(false) ?? 0;
        var map = NewMap(app, doc, options, latest + 1);
        db.ProductMaps.Add(map);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        db.MapPages.AddRange(doc.Pages.Select(p => ToPage(map, p)));
        db.Features.AddRange(doc.Features.Select(f => ToFeature(map, f)));
        db.ForbiddenRules.AddRange(newRules.Select(r => ToRule(app, r)));
        var (created, updated, unchanged, unpublished) = await UpsertPlaybooksAsync(app, doc.Playbooks, options, ct).ConfigureAwait(false);
        if (options.Audit)
        {
            Audit(map, options.ActorUserId, "map.import", "product_map", map.Id,
                new { app_id = app.Id, map.Version, pages = doc.Pages.Count, playbooks_created = created, playbooks_updated = updated,
                    playbooks_unpublished = unpublished });
            var added = db.ChangeTracker.Entries<ForbiddenRule>().Where(e => e.State == EntityState.Added).Select(e => e.Entity).ToList();
            foreach (var rule in added)
            {
                Audit(map, options.ActorUserId, "forbidden_rule.create", "forbidden_rule", rule.Id,
                    new { rule.Kind, pattern = Api.Json.El(rule.Pattern), rule.Reason, source = "import" });
            }
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var report = new MapImportReport(doc.Pages.Count, doc.Features.Count, created, updated, unchanged, unpublished, newRules.Count,
            doc.ForbiddenRules.Count - newRules.Count);
        return (map, report);
    }

    private static ProductMap NewMap(TargetApp app, MapImportDocument doc, MapImportOptions options, int version) => new()
    {
        Id = options.MapId ?? Guid.CreateVersion7(),
        TenantId = app.TenantId,
        AppId = app.Id,
        Version = version,
        Status = options.MapStatus,
        Source = "import",
        Notes = doc.Notes,
        CreatedBy = options.ActorUserId,
        CreatedAt = DateTimeOffset.UtcNow,
        PublishedAt = options.MapStatus == "published" ? DateTimeOffset.UtcNow : null,
        AppSummary = doc.AppSummary,
        LoginUrlGlobs = [.. doc.LoginUrlGlobs],
        HomeMarker = doc.HomeMarker,
        SampleData = JsonSerializer.SerializeToDocument(doc.SampleData),
    };

    /// <summary>Imported rules whose kind and pattern the app does not have yet (de-duplicated).</summary>
    private async Task<List<ImportForbiddenRule>> NewRulesAsync(Guid appId, IReadOnlyList<ImportForbiddenRule> rules,
        CancellationToken ct)
    {
        if (rules.Count == 0)
        {
            return [];
        }

        var existing = await db.ForbiddenRules.AsNoTracking().Where(r => r.AppId == appId).ToListAsync(ct).ConfigureAwait(false);
        var known = existing.Select(r => RuleKey(r.Kind, r.Pattern.RootElement)).ToHashSet(StringComparer.Ordinal);
        return [.. rules.Where(r => known.Add(RuleKey(r.Kind, r.Pattern)))];
    }

    /// <summary>Kind plus the pattern's properties in name order: equal rules written differently compare equal.</summary>
    internal static string RuleKey(string kind, JsonElement pattern) =>
        kind + "|" + string.Join("|", pattern.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => p.Name + "=" + p.Value.GetRawText()));

    private async Task<(int Created, int Updated, int Unchanged, int Unpublished)> UpsertPlaybooksAsync(TargetApp app,
        IReadOnlyList<ImportPlaybook> playbooks, MapImportOptions options, CancellationToken ct)
    {
        if (playbooks.Count == 0)
        {
            return (0, 0, 0, 0);
        }

        var existing = (await db.Playbooks.Where(p => p.AppId == app.Id).ToListAsync(ct).ConfigureAwait(false))
            .ToDictionary(MapExporter.ExportKeyOf, StringComparer.Ordinal);
        int created = 0, updated = 0, unchanged = 0, unpublished = 0;
        foreach (var imported in playbooks)
        {
            if (!existing.TryGetValue(imported.Key, out var current))
            {
                db.Playbooks.Add(NewPlaybook(app, imported, options.PlaybookStatus));
                created++;
            }
            else if (SameContent(current, imported))
            {
                db.Entry(current).Property(p => p.Key).CurrentValue = imported.Key;
                unchanged++;
            }
            else
            {
                unpublished += current.Status == "published" && options.PlaybookStatus != "published" ? 1 : 0;
                db.Entry(current).CurrentValues.SetValues(Updated(current, imported, options.PlaybookStatus));
                updated++;
            }
        }

        return (created, updated, unchanged, unpublished);
    }

    internal static bool SameContent(Playbook current, ImportPlaybook imported) =>
        current.Intent == imported.Intent
        && current.TriggerPhrases.SequenceEqual(imported.TriggerPhrases, StringComparer.Ordinal)
        && JsonElement.DeepEquals(current.Steps.RootElement, imported.Steps)
        && JsonElement.DeepEquals(current.SuccessCheck.RootElement, imported.SuccessCheck)
        && NullableEquals(current.ParamsSchema?.RootElement, imported.ParamsSchema);

    private static bool NullableEquals(JsonElement? a, JsonElement? b)
    {
        var left = a is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } x ? x : (JsonElement?)null;
        var right = b is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } y ? y : (JsonElement?)null;
        return left is null || right is null ? left is null && right is null : JsonElement.DeepEquals(left.Value, right.Value);
    }

    private static Playbook NewPlaybook(TargetApp app, ImportPlaybook p, string status) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = app.TenantId,
        AppId = app.Id,
        Key = p.Key,
        Intent = p.Intent,
        TriggerPhrases = [.. p.TriggerPhrases],
        Steps = Api.Json.Doc(p.Steps),
        ParamsSchema = Api.Json.DocOrNull(p.ParamsSchema),
        SuccessCheck = Api.Json.Doc(p.SuccessCheck),
        Status = status,
    };

    /// <summary>Same rule as a PUT on the playbook: a changed published playbook becomes the next draft version.</summary>
    private static Playbook Updated(Playbook current, ImportPlaybook p, string status) => new()
    {
        Id = current.Id,
        TenantId = current.TenantId,
        AppId = current.AppId,
        Key = p.Key,
        Intent = p.Intent,
        TriggerPhrases = [.. p.TriggerPhrases],
        IntentEmbedding = null,
        Steps = Api.Json.Doc(p.Steps),
        ParamsSchema = Api.Json.DocOrNull(p.ParamsSchema),
        SuccessCheck = Api.Json.Doc(p.SuccessCheck),
        Status = status,
        Version = current.Status == "published" ? current.Version + 1 : current.Version,
        Runs = current.Runs,
        Successes = current.Successes,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private static MapPage ToPage(ProductMap map, ImportPage p) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = map.TenantId,
        MapId = map.Id,
        PageKey = p.PageKey,
        UrlPattern = p.UrlPattern,
        Title = p.Title,
        Purpose = p.Purpose,
        ScreenshotRef = p.ScreenshotRef,
        ReachSteps = p.ReachSteps is { ValueKind: JsonValueKind.Array } r ? Api.Json.Doc(r) : JsonDocument.Parse("[]"),
        KeyElements = p.KeyElements is { ValueKind: JsonValueKind.Array } k ? Api.Json.Doc(k) : JsonDocument.Parse("[]"),
    };

    private static Feature ToFeature(ProductMap map, ImportFeature f) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = map.TenantId,
        MapId = map.Id,
        Name = f.Name,
        Description = f.Description,
        TalkingPoints = [.. f.TalkingPoints],
        PageKeys = [.. f.PageKeys],
        Audiences = [.. f.Audiences],
        Priority = f.Priority,
    };

    private static ForbiddenRule ToRule(TargetApp app, ImportForbiddenRule r) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = app.TenantId,
        AppId = app.Id,
        Kind = r.Kind,
        Pattern = Api.Json.Doc(r.Pattern),
        Reason = r.Reason,
        Enabled = r.Enabled,
    };

    private void Audit(ProductMap map, Guid? actor, string action, string entityType, Guid entityId, object after) =>
        db.AuditLog.Add(new AuditLogEntry
        {
            Id = Guid.CreateVersion7(),
            TenantId = map.TenantId,
            ActorUserId = actor,
            Action = action,
            EntityType = entityType,
            EntityId = entityId,
            After = JsonSerializer.SerializeToDocument(after, MapImportDocument.Json),
            At = DateTimeOffset.UtcNow,
        });
}
