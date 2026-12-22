using System.Collections.Frozen;
using DemoAgent.Core.Api.Data.Entities;

namespace DemoAgent.Core.Api.Audit;

/// <summary>
/// The configuration entities whose admin changes are audited (ADR 0045). Sessions, visitors, events, briefs, jobs,
/// usage, chunks, rendered deck slides, OAuth states and webhook deliveries are runtime data, not configuration, and
/// are not listed.
/// </summary>
internal static class AuditedEntities
{
    /// <summary>Never in a diff: identity, tenancy (hard rule 7: the entry has its own tenant_id) and timestamps.</summary>
    public static readonly FrozenSet<string> CommonIgnored =
        new[] { "Id", "TenantId", "CreatedAt", "UpdatedAt" }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenDictionary<Type, AuditedEntity> ByType = new Dictionary<Type, AuditedEntity>
    {
        [typeof(Tenant)] = new("tenant", Set()),
        [typeof(User)] = new("user", Set("LastLoginAt")),
        [typeof(TargetApp)] = new("target_app", Set()),
        [typeof(ProductMap)] = new("product_map", Set()),
        [typeof(MapPage)] = new("product_map", Set("MapId"), "pages", nameof(MapPage.MapId), nameof(MapPage.PageKey)),
        [typeof(Feature)] = new("product_map", Set("MapId"), "features", nameof(Feature.MapId), nameof(Feature.Name)),
        [typeof(ForbiddenRule)] = new("forbidden_rule", Set()),
        [typeof(Playbook)] = new("playbook", Set("Runs", "Successes", "IntentEmbedding")),
        [typeof(Persona)] = new("persona", Set()),
        [typeof(KnowledgeSource)] = new("knowledge_source", Set("Status", "LastIngestedAt", "LastError", "ChunkCount")),
        [typeof(LinkToken)] = new("link", Set("Uses")),
        [typeof(Integration)] = new("integration", Set("Status", "LastError")),
        [typeof(Deck)] = new("deck", Set("Status", "SlideCount", "LastError", "RenderedAt")),
    }.ToFrozenDictionary();

    /// <summary>The audit rule for <paramref name="clrType"/>, or null when the type is not configuration.</summary>
    public static AuditedEntity? For(Type clrType)
    {
        ArgumentNullException.ThrowIfNull(clrType);
        return ByType.GetValueOrDefault(clrType);
    }

    public static IEnumerable<Type> Types => ByType.Keys;

    private static FrozenSet<string> Set(params string[] names) => names.ToFrozenSet(StringComparer.Ordinal);
}
