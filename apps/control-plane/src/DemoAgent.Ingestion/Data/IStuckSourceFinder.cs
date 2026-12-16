namespace DemoAgent.Ingestion.Data;

/// <summary>
/// The only cross-tenant read of the Ingestion service (ops role, BYPASSRLS; ADR 0040): which sources are stuck in
/// <c>ingesting</c>. It returns ids only; every change is made under RLS with the row's tenant.
/// </summary>
internal interface IStuckSourceFinder
{
    /// <summary>Up to <paramref name="limit"/> sources <c>ingesting</c> since before <paramref name="stuckBefore"/>, oldest first.</summary>
    Task<IReadOnlyList<StuckSource>> FindAsync(DateTimeOffset stuckBefore, int limit, CancellationToken ct);
}
