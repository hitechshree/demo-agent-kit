namespace DemoAgent.Core.Api.Audit;

/// <summary>
/// How changes to one entity type appear in the audit log. A child type (map pages, features) has no entries of its
/// own: its changes are summarised by key under <see cref="ChildGroup"/> in its parent's entry.
/// </summary>
/// <param name="EntityType">The <c>entity_type</c> written to the audit log (the parent's for a child type).</param>
/// <param name="Ignored">Properties left out of the diff: runtime counters and status written by jobs, not admins.</param>
/// <param name="ChildGroup">For a child type: the key in the parent's diff (<c>pages</c>, <c>features</c>).</param>
/// <param name="ParentId">For a child type: the property holding the parent's id.</param>
/// <param name="ChildKey">For a child type: the property that names a child in the summary.</param>
internal sealed record AuditedEntity(
    string EntityType,
    IReadOnlySet<string> Ignored,
    string? ChildGroup = null,
    string? ParentId = null,
    string? ChildKey = null)
{
    public bool IsChild => ChildGroup is not null;
}
