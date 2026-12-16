namespace DemoAgent.Shared.Storage;

/// <summary>
/// Logical buckets, also the DI keys of the <see cref="IObjectStore"/> registrations. <see cref="Sessions"/>: worker
/// artefacts under <c>tenants/&lt;tenant&gt;/sessions/&lt;session&gt;/</c>; <see cref="Knowledge"/>: uploaded documents
/// under <c>tenant/&lt;tenant&gt;/knowledge/</c>.
/// </summary>
public static class ObjectBuckets
{
    public const string Sessions = "sessions";
    public const string Knowledge = "knowledge";
}
