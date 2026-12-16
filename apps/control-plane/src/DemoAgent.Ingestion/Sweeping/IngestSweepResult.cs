namespace DemoAgent.Ingestion.Sweeping;

/// <summary>Counts of one sweep (ADR 0040).</summary>
internal sealed record IngestSweepResult(int Requeued, int Failed, int Skipped, int RequeueFailed);
