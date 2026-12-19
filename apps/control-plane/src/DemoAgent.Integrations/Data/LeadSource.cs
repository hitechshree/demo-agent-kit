namespace DemoAgent.Integrations.Data;

/// <summary>
/// What a CRM sync and the <c>brief.ready</c> webhook need from a stored brief and its visitor. The email is the
/// visitor's real address (it goes to the tenant's own CRM); it is never logged (hard rule 12).
/// </summary>
public sealed record LeadSource(
    Guid BriefId, Guid SessionId, string? Email, string? Name, string? Company, string? Role, string LeadScore, string Summary,
    string? NextStep, string BriefJson);
