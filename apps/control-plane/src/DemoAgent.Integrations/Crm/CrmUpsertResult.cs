namespace DemoAgent.Integrations.Crm;

/// <summary>The CRM record (contact or lead) and the note/task/activity created for the brief.</summary>
public sealed record CrmUpsertResult(string RecordId, string? ActivityId);
