namespace DemoAgent.Ingestion.DocAi;

/// <summary>Sarvam Document AI parse jobs (hard rule 11: a fake in tests). Throws <see cref="DocAiException"/>.</summary>
internal interface ISarvamDocAiClient
{
    /// <summary>Submits one file (at most 20 pages), waits for the job and returns its Markdown.</summary>
    Task<DocAiResult> ParseAsync(byte[] file, string fileName, string? language, CancellationToken ct);
}
