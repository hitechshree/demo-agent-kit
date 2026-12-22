using System.Text.Json.Nodes;

namespace DemoAgent.Integrations.Crm;

/// <summary>
/// One CRM vendor (hard rule 11: every connector has a fake, <see cref="FakeCrmConnector"/>). Real adapters follow the
/// vendors' public REST docs and are never called by default test runs.
/// </summary>
public interface ICrmConnector
{
    /// <summary>hubspot, salesforce, zoho or freshsales.</summary>
    string Type { get; }

    /// <summary>
    /// Creates the DemoAgent custom properties/fields when missing (idempotent: "already exists" is success) and
    /// returns config entries to store (for example generated field API names and <c>fields_ready</c>).
    /// </summary>
    Task<JsonObject> EnsureFieldsAsync(CrmConnection connection, CancellationToken ct);

    /// <summary>Upserts the contact/lead by email and attaches the brief as a note, task or activity.</summary>
    Task<CrmUpsertResult> UpsertLeadAsync(CrmConnection connection, CrmLead lead, CancellationToken ct);
}
