using System.Text.Json;
using System.Text.Json.Serialization;

namespace DemoAgent.Core.Api.Maps;

/// <summary>
/// The product map import/export document, format v1: packages/contracts/schemas/api/product_map_import.json,
/// documented in docs/runbooks/product-map-format.md (ADR 0021). The schema is the contract; these records are its
/// typed view after the document passed schema validation.
/// </summary>
internal sealed record MapImportDocument
{
    public const int CurrentFormatVersion = 1;

    public int FormatVersion { get; init; } = CurrentFormatVersion;

    /// <summary>Informational on export; ignored on import.</summary>
    public MapImportApp? App { get; init; }

    public string? Notes { get; init; }

    public string? AppSummary { get; init; }

    public IReadOnlyList<string> LoginUrlGlobs { get; init; } = [];

    public string? HomeMarker { get; init; }

    public IReadOnlyList<ImportPage> Pages { get; init; } = [];

    public IReadOnlyList<ImportFeature> Features { get; init; } = [];

    public IReadOnlyList<ImportForbiddenRule> ForbiddenRules { get; init; } = [];

    public IReadOnlyList<ImportPlaybook> Playbooks { get; init; } = [];

    public IReadOnlyDictionary<string, string> SampleData { get; init; } = new Dictionary<string, string>();

    /// <summary>snake_case like the HTTP API; dictionary keys (sample data names) are kept as written.</summary>
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DictionaryKeyPolicy = null,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };
}

internal sealed record MapImportApp(string? Name, string? BaseUrl, IReadOnlyList<string>? UrlAllowlist);

internal sealed record ImportPage
{
    public required string PageKey { get; init; }

    public required string UrlPattern { get; init; }

    public required string Title { get; init; }

    public string Purpose { get; init; } = string.Empty;

    /// <summary>Navigation: typed tool steps that reach the page from the home page (JSON array).</summary>
    public JsonElement? ReachSteps { get; init; }

    /// <summary><c>[{role, name, note}]</c> (JSON array).</summary>
    public JsonElement? KeyElements { get; init; }

    public string? ScreenshotRef { get; init; }
}

internal sealed record ImportFeature
{
    public required string Name { get; init; }

    public string Description { get; init; } = string.Empty;

    public IReadOnlyList<string> TalkingPoints { get; init; } = [];

    public required IReadOnlyList<string> PageKeys { get; init; }

    public IReadOnlyList<string> Audiences { get; init; } = [];

    public int Priority { get; init; } = 3;
}

internal sealed record ImportForbiddenRule
{
    public required string Kind { get; init; }

    public required JsonElement Pattern { get; init; }

    public required string Reason { get; init; }

    public bool Enabled { get; init; } = true;
}

internal sealed record ImportPlaybook
{
    public required string Key { get; init; }

    public required string Intent { get; init; }

    public required IReadOnlyList<string> TriggerPhrases { get; init; }

    public required JsonElement Steps { get; init; }

    public JsonElement? ParamsSchema { get; init; }

    public required JsonElement SuccessCheck { get; init; }
}

/// <summary>
/// What an import changed, returned with the new draft. <c>PlaybooksUnpublished</c> counts changed published playbooks
/// that went back to draft (they leave live demos until an admin publishes them again).
/// </summary>
internal sealed record MapImportReport(
    int Pages, int Features, int PlaybooksCreated, int PlaybooksUpdated, int PlaybooksUnchanged, int PlaybooksUnpublished,
    int ForbiddenRulesAdded, int ForbiddenRulesExisting);
