using System.Text.Json.Nodes;

namespace DemoAgent.Integrations.Crm;

/// <summary>
/// Freshsales (Freshworks CRM) REST API (developers.freshworks.com/crm): API key auth (<c>Token token=...</c>),
/// contact upsert by email, note on the contact. Freshsales has no public API to create custom fields, so
/// <see cref="EnsureFieldsAsync"/> only checks that the admin created <c>cf_demoagent_lead_score</c> and
/// <c>cf_demoagent_next_step</c>; missing ones are listed in config and left out of the upsert (ADR 0026).
/// </summary>
public sealed class FreshsalesConnector(HttpClient http) : ICrmConnector
{
    public const string DomainKey = "domain";
    private const string Vendor = "Freshsales";

    public string Type => "freshsales";

    public async Task<JsonObject> EnsureFieldsAsync(CrmConnection connection, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var fields = await SendAsync(HttpMethod.Get, "api/settings/contacts/fields", connection, null, "list fields", ct)
            .ConfigureAwait(false);
        var names = (fields?["fields"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(f => f["name"] is JsonValue v && v.TryGetValue<string>(out var n) ? n : null)
            .Where(n => n is not null)
            .ToHashSet(StringComparer.Ordinal);
        var missing = new[] { CrmFields.FreshsalesLeadScore, CrmFields.FreshsalesNextStep }.Where(n => !names.Contains(n)).ToArray();
        return new JsonObject
        {
            [CrmFields.FieldsReady] = missing.Length == 0,
            [CrmFields.MissingFields] = new JsonArray([.. missing.Select(m => (JsonNode)m)]),
        };
    }

    public async Task<CrmUpsertResult> UpsertLeadAsync(CrmConnection connection, CrmLead lead, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(lead);
        var missing = (connection.Config[CrmFields.MissingFields] as JsonArray ?? [])
            .Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).ToHashSet(StringComparer.Ordinal);
        var custom = new JsonObject();
        if (!missing.Contains(CrmFields.FreshsalesLeadScore))
        {
            custom[CrmFields.FreshsalesLeadScore] = lead.LeadScore;
        }

        if (lead.NextStep is not null && !missing.Contains(CrmFields.FreshsalesNextStep))
        {
            custom[CrmFields.FreshsalesNextStep] = lead.NextStep;
        }

        var contact = new JsonObject { ["email"] = lead.Email, ["custom_field"] = custom };
        if (lead.FirstName is not null)
        {
            contact["first_name"] = lead.FirstName;
        }

        if (lead.LastName is not null)
        {
            contact["last_name"] = lead.LastName;
        }

        if (lead.Title is not null)
        {
            contact["job_title"] = lead.Title;
        }

        var body = new JsonObject
        {
            ["unique_identifier"] = new JsonObject { ["emails"] = lead.Email },
            ["contact"] = contact,
        };
        var upserted = await SendAsync(HttpMethod.Post, "api/contacts/upsert", connection, body, "upsert contact", ct).ConfigureAwait(false);
        var contactId = CrmHttp.RequireString(upserted, Vendor, "upsert contact", "contact", "id");
        var note = new JsonObject
        {
            ["note"] = new JsonObject
            {
                ["description"] = lead.NoteTitle + "\n\n" + lead.NoteBody,
                ["targetable_type"] = "Contact",
                ["targetable_id"] = contactId,
            },
        };
        var created = await SendAsync(HttpMethod.Post, "api/notes", connection, note, "create note", ct).ConfigureAwait(false);
        return new CrmUpsertResult(contactId, CrmHttp.RequireString(created, Vendor, "create note", "note", "id"));
    }

    private Task<JsonNode?> SendAsync(HttpMethod method, string relative, CrmConnection connection, JsonNode? body, string operation,
        CancellationToken ct)
    {
        var uri = new Uri(CrmHosts.FreshsalesBase(connection.Setting(DomainKey)), relative);
        // Freshsales expects the literal scheme "Token" with the parameter "token=<api key>".
        return CrmHttp.SendAsync(http, CrmHttp.Json(method, uri, "Token", "token=" + connection.AccessToken, body), Vendor, operation, ct);
    }
}
