namespace DemoAgent.Integrations.Crm;

/// <summary>
/// One lead in vendor-neutral form, mapped per 03-api.md section 6. <see cref="Email"/> is the upsert key. Never
/// logged (hard rule 12).
/// </summary>
public sealed record CrmLead(
    string Email, string? FirstName, string? LastName, string? Company, string? CompanyDomain, string? Title, string LeadScore,
    string? NextStep, string NoteTitle, string NoteBody, DateTimeOffset At);
