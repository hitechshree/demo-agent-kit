namespace DemoAgent.Ingestion.DocAi;

/// <summary>Pages each tenant sent to Sarvam this month (core.usage_monthly.doc_parse_pages, ADR 0037).</summary>
internal interface IDocParseUsageStore
{
    /// <summary>Adds <paramref name="pages"/> when the month's total stays within <paramref name="cap"/>; false otherwise.</summary>
    Task<bool> TryReserveAsync(Guid tenantId, int pages, int cap, CancellationToken ct);

    /// <summary>Adds pages without a cap check (Sarvam reported more pages than were reserved).</summary>
    Task AddAsync(Guid tenantId, int pages, CancellationToken ct);
}
