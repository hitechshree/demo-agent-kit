namespace DemoAgent.Core.Api.Retention;

/// <summary>A tenant and its <c>data_retention_days</c> (7-3650, 02-database.md).</summary>
public sealed record TenantRetention(Guid TenantId, int RetentionDays);
