namespace DemoAgent.Ingestion.Fetching;

/// <summary>Fetches one URL for the crawler. Implementations enforce the network rules (ADR 0017).</summary>
internal interface IResourceFetcher
{
    /// <summary>
    /// GETs <paramref name="uri"/>, following at most a few redirects, each of which must satisfy
    /// <paramref name="inScope"/>. Throws <see cref="IngestionException"/> for anything not fetched.
    /// </summary>
    Task<FetchedResource> FetchAsync(Uri uri, Func<Uri, bool> inScope, CancellationToken ct);
}
