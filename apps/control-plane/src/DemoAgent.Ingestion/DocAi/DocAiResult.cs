namespace DemoAgent.Ingestion.DocAi;

/// <summary>Markdown of a parsed file and the pages Sarvam reported (billed pages; 0 when not reported).</summary>
internal sealed record DocAiResult(string Markdown, int Pages);
