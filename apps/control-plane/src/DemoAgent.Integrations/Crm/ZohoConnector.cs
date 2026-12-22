using System.Text.Json.Nodes;

namespace DemoAgent.Integrations.Crm;

/// <summary>
/// Zoho CRM REST API v6 (zoho.com/crm/developer/docs): custom Lead fields through the fields settings API (Zoho
/// generates the API names, stored in config), Leads upsert with <c>duplicate_check_fields = Email</c>, and a note
/// on the lead. Calls go to the tenant's data-centre API domain from the token response (<see cref="CrmHosts"/>).
/// </summary>
public sealed class ZohoConnector(HttpClient http) : ICrmConnector
{
    public const string ApiDomainKey = "api_domain";
    public const string AccountsServerKey = "accounts_server";
    private const string Vendor = "Zoho CRM";

    public string Type => "zoho";

    public async Task<JsonObject> EnsureFieldsAsync(CrmConnection connection, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var existing = await SendAsync(HttpMethod.Get, "settings/fields?module=Leads", connection, null, "list fields", ct)
            .ConfigureAwait(false);
        var byLabel = (existing?["fields"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Where(f => f["field_label"] is JsonValue && f["api_name"] is JsonValue)
            .GroupBy(f => f["field_label"]!.GetValue<string>(), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First()["api_name"]!.GetValue<string>(), StringComparer.Ordinal);

        var result = new JsonObject();
        foreach (var (label, key, length, fallback) in new[]
                 {
                     (CrmFields.ZohoLeadScoreLabel, CrmFields.LeadScoreField, 20, CrmFields.ZohoLeadScoreDefault),
                     (CrmFields.ZohoNextStepLabel, CrmFields.NextStepField, CrmFields.NextStepMaxLength, CrmFields.ZohoNextStepDefault),
                 })
        {
            if (byLabel.TryGetValue(label, out var apiName))
            {
                result[key] = apiName;
                continue;
            }

            var body = new JsonObject
            {
                ["fields"] = new JsonArray(new JsonObject { ["field_label"] = label, ["data_type"] = "text", ["length"] = length }),
            };
            var created = await SendAsync(HttpMethod.Post, "settings/fields?module=Leads", connection, body, "create field", ct)
                .ConfigureAwait(false);
            result[key] = created?["fields"]?[0]?["details"]?["api_name"] is JsonValue v && v.TryGetValue<string>(out var name)
                ? name
                : fallback;
        }

        result[CrmFields.FieldsReady] = true;
        return result;
    }

    public async Task<CrmUpsertResult> UpsertLeadAsync(CrmConnection connection, CrmLead lead, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(lead);
        var record = new JsonObject
        {
            ["Email"] = lead.Email,
            ["Last_Name"] = lead.LastName ?? lead.FirstName ?? "[not provided]",
            ["Company"] = lead.Company ?? lead.CompanyDomain ?? "[not provided]",
            [connection.Setting(CrmFields.LeadScoreField) ?? CrmFields.ZohoLeadScoreDefault] = lead.LeadScore,
        };
        if (lead.LastName is not null && lead.FirstName is not null)
        {
            record["First_Name"] = lead.FirstName;
        }

        if (lead.Title is not null)
        {
            record["Designation"] = lead.Title;
        }

        if (lead.NextStep is not null)
        {
            record[connection.Setting(CrmFields.NextStepField) ?? CrmFields.ZohoNextStepDefault] = lead.NextStep;
        }

        var upsert = new JsonObject
        {
            ["data"] = new JsonArray(record),
            ["duplicate_check_fields"] = new JsonArray("Email"),
        };
        var result = await SendAsync(HttpMethod.Post, "Leads/upsert", connection, upsert, "upsert lead", ct).ConfigureAwait(false);
        var status = result?["data"]?[0]?["status"] is JsonValue s && s.TryGetValue<string>(out var text) ? text : null;
        if (!string.Equals(status, "success", StringComparison.OrdinalIgnoreCase))
        {
            throw new CrmException(CrmFailure.Permanent, $"{Vendor} upsert lead: record status {status ?? "missing"}");
        }

        var leadId = CrmHttp.RequireString(result, Vendor, "upsert lead", "data", "0", "details", "id");
        var note = new JsonObject
        {
            ["data"] = new JsonArray(new JsonObject { ["Note_Title"] = lead.NoteTitle, ["Note_Content"] = lead.NoteBody }),
        };
        var created = await SendAsync(HttpMethod.Post, $"Leads/{Uri.EscapeDataString(leadId)}/Notes", connection, note, "create note", ct)
            .ConfigureAwait(false);
        return new CrmUpsertResult(leadId, CrmHttp.RequireString(created, Vendor, "create note", "data", "0", "details", "id"));
    }

    private Task<JsonNode?> SendAsync(HttpMethod method, string relative, CrmConnection connection, JsonNode? body, string operation,
        CancellationToken ct)
    {
        var uri = new Uri(CrmHosts.ZohoApiDomain(connection.Setting(ApiDomainKey)), "/crm/v6/" + relative);
        return CrmHttp.SendAsync(http, CrmHttp.Json(method, uri, "Zoho-oauthtoken", connection.AccessToken, body), Vendor, operation, ct);
    }
}
