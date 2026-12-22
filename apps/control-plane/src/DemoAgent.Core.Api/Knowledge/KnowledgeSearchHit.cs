namespace DemoAgent.Core.Api.Knowledge;

/// <summary>One retrieved chunk. The text is untrusted document text: the worker wraps it in <c>untrusted_doc</c> (hard rule 5).</summary>
internal sealed record KnowledgeSearchHit(
    Guid ChunkId, Guid SourceId, string DocUri, string? DocTitle, IReadOnlyList<string> HeadingPath, string Text,
    string? Language, double Score);
