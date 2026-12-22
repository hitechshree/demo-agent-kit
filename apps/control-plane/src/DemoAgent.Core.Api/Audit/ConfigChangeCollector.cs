using System.Collections;
using System.Text.Json;
using System.Text.Json.Nodes;
using DemoAgent.Core.Api.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace DemoAgent.Core.Api.Audit;

/// <summary>
/// Builds one audit entry per changed configuration entity from the change tracker (ADR 0045):
/// <c>&lt;entity_type&gt;.created|updated|deleted</c> with a diff of the changed fields (created: every field in
/// <c>after</c>; deleted: every field in <c>before</c>), secrets redacted by <see cref="AuditRedactor"/>. Child rows
/// (map pages, features) are summarised by key in their map's entry. An entity that already has an explicit audit entry
/// in the same save (for example <c>map.publish</c>) gets no second, generic one. Updates that change only ignored
/// fields produce nothing.
/// </summary>
internal static class ConfigChangeCollector
{
    private static readonly JsonNamingPolicy Snake = JsonNamingPolicy.SnakeCaseLower;

    public static IReadOnlyList<AuditLogEntry> Collect(IEnumerable<EntityEntry> entries, Guid? actorUserId, string? ipHash,
        DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var changed = entries.Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted).ToList();
        var explicitIds = changed.Where(e => e.State == EntityState.Added).Select(e => e.Entity).OfType<AuditLogEntry>()
            .Select(a => a.EntityId).OfType<Guid>().ToHashSet();
        var drafts = new Dictionary<Guid, Draft>();
        foreach (var entry in changed)
        {
            var rule = AuditedEntities.For(entry.Metadata.ClrType);
            if (rule is null)
            {
                continue;
            }

            if (rule.IsChild)
            {
                var parent = (Guid)entry.Property(rule.ParentId!).CurrentValue!;
                Get(drafts, parent, rule.EntityType, TenantOf(entry)).AddChild(rule, entry);
                continue;
            }

            var id = (Guid)entry.Property("Id").CurrentValue!;
            Get(drafts, id, rule.EntityType, TenantOf(entry)).SetOwn(rule, entry);
        }

        return [.. drafts.Where(d => !explicitIds.Contains(d.Key)).Select(d => d.Value.ToEntry(d.Key, actorUserId, ipHash, at))
            .OfType<AuditLogEntry>()];
    }

    private static Draft Get(Dictionary<Guid, Draft> drafts, Guid id, string entityType, Guid tenantId)
    {
        if (!drafts.TryGetValue(id, out var draft))
        {
            draft = new Draft(entityType, tenantId);
            drafts[id] = draft;
        }

        return draft;
    }

    private static Guid TenantOf(EntityEntry entry) =>
        (Guid)(entry.Metadata.FindProperty("TenantId") is { } tenant ? entry.Property(tenant.Name).CurrentValue! : entry.Property("Id").CurrentValue!);

    /// <summary>Changed fields as (before, after); for a created or deleted entity one side is null.</summary>
    internal static (JsonObject? Before, JsonObject? After) Diff(EntityEntry entry, AuditedEntity rule)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(rule);
        var properties = entry.Properties.Where(p => !AuditedEntities.CommonIgnored.Contains(p.Metadata.Name)
            && !rule.Ignored.Contains(p.Metadata.Name)).ToList();
        switch (entry.State)
        {
            case EntityState.Added:
                return (null, Snapshot(properties, p => p.CurrentValue));
            case EntityState.Deleted:
                return (Snapshot(properties, p => p.OriginalValue), null);
            default:
                var before = new JsonObject();
                var after = new JsonObject();
                foreach (var p in properties.Where(p => !RawEquals(p.OriginalValue, p.CurrentValue)))
                {
                    var name = Snake.ConvertName(p.Metadata.Name);
                    before[name] = AuditRedactor.Value(p.Metadata.Name, p.OriginalValue);
                    after[name] = AuditRedactor.Value(p.Metadata.Name, p.CurrentValue);
                }

                return (before, after);
        }
    }

    private static JsonObject Snapshot(IEnumerable<PropertyEntry> properties, Func<PropertyEntry, object?> value)
    {
        var result = new JsonObject();
        foreach (var p in properties)
        {
            if (value(p) is { } v)
            {
                result[Snake.ConvertName(p.Metadata.Name)] = AuditRedactor.Value(p.Metadata.Name, v);
            }
        }

        return result;
    }

    /// <summary>Raw comparison, so a change to a redacted field is still recorded (as a change without values).</summary>
    internal static bool RawEquals(object? a, object? b) => (a, b) switch
    {
        (null, null) => true,
        (null, _) or (_, null) => false,
        // jsonb does not keep key order or spacing: compare JSON by content.
        (JsonDocument x, JsonDocument y) => JsonElement.DeepEquals(x.RootElement, y.RootElement),
        (string x, string y) => string.Equals(x, y, StringComparison.Ordinal),
        (IEnumerable x, IEnumerable y) => x.Cast<object?>().SequenceEqual(y.Cast<object?>()),
        _ => a.Equals(b),
    };

    private sealed class Draft(string entityType, Guid tenantId)
    {
        private readonly SortedDictionary<string, SortedDictionary<string, ChildChange>> _children = new(StringComparer.Ordinal);
        private EntityState? _state;
        private JsonObject? _before;
        private JsonObject? _after;

        public void SetOwn(AuditedEntity rule, EntityEntry entry)
        {
            _state = entry.State;
            (_before, _after) = Diff(entry, rule);
        }

        public void AddChild(AuditedEntity rule, EntityEntry entry)
        {
            var key = entry.Property(rule.ChildKey!).CurrentValue?.ToString() ?? string.Empty;
            if (!_children.TryGetValue(rule.ChildGroup!, out var group))
            {
                group = new SortedDictionary<string, ChildChange>(StringComparer.Ordinal);
                _children[rule.ChildGroup!] = group;
            }

            var change = group.GetValueOrDefault(key) ?? new ChildChange();
            var (before, after) = Diff(entry, rule);
            group[key] = entry.State switch
            {
                EntityState.Added => change with { Added = after },
                EntityState.Deleted => change with { Removed = before },
                _ => change with { Modified = change.Modified || (after?.Count ?? 0) > 0 },
            };
        }

        public AuditLogEntry? ToEntry(Guid id, Guid? actor, string? ipHash, DateTimeOffset at)
        {
            var summary = ChildSummary();
            var verb = _state switch
            {
                EntityState.Added => "created",
                EntityState.Deleted => "deleted",
                _ => "updated",
            };
            var after = _after;
            if (summary.Count > 0)
            {
                after ??= new JsonObject();
                foreach (var (group, node) in summary)
                {
                    after[group] = node;
                }
            }

            if (verb == "updated" && (after is null || after.Count == 0))
            {
                return null;
            }

            return new AuditLogEntry
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ActorUserId = actor,
                Action = $"{entityType}.{verb}",
                EntityType = entityType,
                EntityId = id,
                Before = _before is { Count: > 0 } ? JsonSerializer.SerializeToDocument(_before) : null,
                After = after is { Count: > 0 } ? JsonSerializer.SerializeToDocument(after) : null,
                IpHash = ipHash,
                At = at,
            };
        }

        private List<(string Group, JsonObject Node)> ChildSummary()
        {
            var result = new List<(string, JsonObject)>();
            foreach (var (group, changes) in _children)
            {
                var added = new List<string>();
                var removed = new List<string>();
                var modified = new List<string>();
                foreach (var (key, change) in changes)
                {
                    var list = change switch
                    {
                        { Added: not null, Removed: not null } => JsonNode.DeepEquals(change.Added, change.Removed) ? null : modified,
                        { Added: not null } => added,
                        { Removed: not null } => removed,
                        { Modified: true } => modified,
                        _ => null,
                    };
                    list?.Add(key);
                }

                var node = new JsonObject();
                AddList(node, "added", added);
                AddList(node, "removed", removed);
                AddList(node, "changed", modified);
                if (node.Count > 0)
                {
                    result.Add((group, node));
                }
            }

            return result;
        }

        private static void AddList(JsonObject node, string name, List<string> keys)
        {
            if (keys.Count == 0)
            {
                return;
            }

            node[name] = new JsonArray([.. keys.Take(AuditRedactor.MaxItems).Select(k => (JsonNode?)JsonValue.Create(AuditRedactor.Text(k)))]);
            if (keys.Count > AuditRedactor.MaxItems)
            {
                node[name + "_count"] = keys.Count;
            }
        }
    }

    private sealed record ChildChange(JsonObject? Added = null, JsonObject? Removed = null, bool Modified = false);
}
