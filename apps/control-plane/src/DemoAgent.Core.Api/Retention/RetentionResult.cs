namespace DemoAgent.Core.Api.Retention;

/// <summary>
/// Counts of one retention run. <see cref="SkippedSessions"/> kept their rows because an artefact could not be deleted.
/// <see cref="OrphanSessions"/>/<see cref="OrphanArtefacts"/>: object-store folders of sessions that no longer exist.
/// </summary>
public sealed record RetentionResult(
    int Tenants,
    int Sessions,
    int Artefacts,
    int SkippedSessions,
    int Visitors = 0,
    int OrphanSessions = 0,
    int OrphanArtefacts = 0,
    int MeetingUrls = 0,
    int Partitions = 0)
{
    public RetentionResult Add(RetentionResult other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return new RetentionResult(Tenants + other.Tenants, Sessions + other.Sessions, Artefacts + other.Artefacts,
            SkippedSessions + other.SkippedSessions, Visitors + other.Visitors, OrphanSessions + other.OrphanSessions,
            OrphanArtefacts + other.OrphanArtefacts, MeetingUrls + other.MeetingUrls, Partitions + other.Partitions);
    }
}
