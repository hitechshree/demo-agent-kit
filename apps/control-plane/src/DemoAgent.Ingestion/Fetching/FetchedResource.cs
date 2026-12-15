namespace DemoAgent.Ingestion.Fetching;

/// <summary>A fetched URL after redirects: final address, media type (lower case, no parameters) and body.</summary>
internal sealed record FetchedResource(Uri Uri, string? MediaType, byte[] Body);
