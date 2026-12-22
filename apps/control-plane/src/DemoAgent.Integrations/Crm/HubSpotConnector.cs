using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;

namespace DemoAgent.Integrations.Crm;

/// <summary>
/// HubSpot CRM v3/v4 (developers.hubspot.com): contact properties, batch upsert by email, company by domain, note
/// engagement associated to the contact (association type 202, note to contact).
/// </summary>
public sealed class HubSpotConnector(HttpClient http) : ICrmConnector
{
    public static readonly Uri ApiBase = new("https://api.hubapi.com");
    private const string Vendor = "HubSpot";
    private const int NoteToContact = 202;

    public string Type => "hubspot";

    public async Task<JsonObject> EnsureFieldsAsync(CrmConnection connection, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        foreach (var (name, label, fieldType) in new[]
                 {
                     (CrmFields.HubSpotLeadScore, "DemoAgent lead score", "text"),
                     (CrmFields.HubSpotNextStep, "DemoAgent next step", "textarea"),
                 })
        {
            var body = new JsonObject
            {
                ["name"] = name, ["label"] = label, ["type"] = "string", ["fieldType"] = fieldType,
                ["groupName"] = "contactinformation", ["description"] = "Set by the DemoAgent AI demo agent.",
            };
            // 409 Conflict: the property exists already (a reconnect), which is what we want.
            await SendAsync(HttpMethod.Post, "/crm/v3/properties/contacts", connection, body, "create property", ct,
                HttpStatusCode.Conflict).ConfigureAwait(false);
        }

        return new JsonObject { [CrmFields.FieldsReady] = true };
    }

    public async Task<CrmUpsertResult> UpsertLeadAsync(CrmConnection connection, CrmLead lead, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(lead);
        var properties = new JsonObject { ["email"] = lead.Email, [CrmFields.HubSpotLeadScore] = lead.LeadScore };
        Put(properties, "firstname", lead.FirstName);
        Put(properties, "lastname", lead.LastName);
        Put(properties, "company", lead.Company);
        Put(properties, "jobtitle", lead.Title);
        Put(properties, CrmFields.HubSpotNextStep, lead.NextStep);
        var upsert = new JsonObject
        {
            ["inputs"] = new JsonArray(new JsonObject { ["idProperty"] = "email", ["id"] = lead.Email, ["properties"] = properties }),
        };
        var upserted = await SendAsync(HttpMethod.Post, "/crm/v3/objects/contacts/batch/upsert", connection, upsert, "upsert contact", ct)
            .ConfigureAwait(false);
        var contactId = CrmHttp.RequireString(upserted, Vendor, "upsert contact", "results", "0", "id");

        if (lead.CompanyDomain is { } domain)
        {
            var companyId = await CompanyAsync(connection, domain, lead.Company, ct).ConfigureAwait(false);
            await SendAsync(HttpMethod.Put, $"/crm/v4/objects/contact/{Uri.EscapeDataString(contactId)}/associations/default/company/"
                + Uri.EscapeDataString(companyId), connection, null, "associate company", ct).ConfigureAwait(false);
        }

        var note = new JsonObject
        {
            ["properties"] = new JsonObject
            {
                ["hs_timestamp"] = lead.At.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
                ["hs_note_body"] = lead.NoteBody,
            },
            ["associations"] = new JsonArray(new JsonObject
            {
                ["to"] = new JsonObject { ["id"] = contactId },
                ["types"] = new JsonArray(new JsonObject
                {
                    ["associationCategory"] = "HUBSPOT_DEFINED", ["associationTypeId"] = NoteToContact,
                }),
            }),
        };
        var created = await SendAsync(HttpMethod.Post, "/crm/v3/objects/notes", connection, note, "create note", ct).ConfigureAwait(false);
        return new CrmUpsertResult(contactId, CrmHttp.RequireString(created, Vendor, "create note", "id"));
    }

    private async Task<string> CompanyAsync(CrmConnection connection, string domain, string? name, CancellationToken ct)
    {
        var search = new JsonObject
        {
            ["filterGroups"] = new JsonArray(new JsonObject
            {
                ["filters"] = new JsonArray(new JsonObject { ["propertyName"] = "domain", ["operator"] = "EQ", ["value"] = domain }),
            }),
            ["limit"] = 1,
        };
        var found = await SendAsync(HttpMethod.Post, "/crm/v3/objects/companies/search", connection, search, "search company", ct)
            .ConfigureAwait(false);
        if (found?["results"] is JsonArray { Count: > 0 })
        {
            return CrmHttp.RequireString(found, Vendor, "search company", "results", "0", "id");
        }

        var properties = new JsonObject { ["domain"] = domain };
        Put(properties, "name", name);
        var created = await SendAsync(HttpMethod.Post, "/crm/v3/objects/companies", connection,
            new JsonObject { ["properties"] = properties }, "create company", ct).ConfigureAwait(false);
        return CrmHttp.RequireString(created, Vendor, "create company", "id");
    }

    private Task<JsonNode?> SendAsync(HttpMethod method, string path, CrmConnection connection, JsonNode? body, string operation,
        CancellationToken ct, params HttpStatusCode[] alsoOk) =>
        CrmHttp.SendAsync(http, CrmHttp.Json(method, new Uri(ApiBase, path), "Bearer", connection.AccessToken, body), Vendor, operation,
            ct, alsoOk);

    private static void Put(JsonObject target, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            target[key] = value;
        }
    }
}
