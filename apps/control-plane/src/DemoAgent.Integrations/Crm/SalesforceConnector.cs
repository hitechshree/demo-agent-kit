using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace DemoAgent.Integrations.Crm;

/// <summary>
/// Salesforce REST API (developer.salesforce.com): custom Lead fields through the Tooling API, Lead upsert by email
/// (SOQL lookup of an unconverted lead, then PATCH or POST), and a completed Task "AI demo" on the lead.
/// The instance URL comes from the token response and is checked by <see cref="CrmHosts"/>.
/// </summary>
public sealed class SalesforceConnector(HttpClient http) : ICrmConnector
{
    public const string ApiVersion = "v62.0";
    public const string InstanceUrlKey = "instance_url";
    private const string Vendor = "Salesforce";

    public string Type => "salesforce";

    public async Task<JsonObject> EnsureFieldsAsync(CrmConnection connection, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        foreach (var (name, label, length) in new[]
                 {
                     (CrmFields.SalesforceLeadScore, "DemoAgent Lead Score", 20),
                     (CrmFields.SalesforceNextStep, "DemoAgent Next Step", CrmFields.NextStepMaxLength),
                 })
        {
            var body = new JsonObject
            {
                ["FullName"] = "Lead." + name,
                ["Metadata"] = new JsonObject { ["label"] = label, ["type"] = "Text", ["length"] = length },
            };
            if (await ExistsAsync(connection, name, ct).ConfigureAwait(false))
            {
                continue; // a reconnect: the field is there already
            }

            await SendAsync(HttpMethod.Post, "tooling/sobjects/CustomField", connection, body, "create field", ct).ConfigureAwait(false);
        }

        return new JsonObject { [CrmFields.FieldsReady] = true };
    }

    public async Task<CrmUpsertResult> UpsertLeadAsync(CrmConnection connection, CrmLead lead, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(lead);
        var fields = new JsonObject
        {
            ["Email"] = lead.Email,
            // LastName and Company are required on Lead.
            ["LastName"] = lead.LastName ?? lead.FirstName ?? "[not provided]",
            ["Company"] = lead.Company ?? lead.CompanyDomain ?? "[not provided]",
            [CrmFields.SalesforceLeadScore] = lead.LeadScore,
        };
        if (lead.LastName is not null && lead.FirstName is not null)
        {
            fields["FirstName"] = lead.FirstName;
        }

        if (lead.Title is not null)
        {
            fields["Title"] = lead.Title;
        }

        if (lead.NextStep is not null)
        {
            fields[CrmFields.SalesforceNextStep] = lead.NextStep;
        }

        var soql = $"SELECT Id FROM Lead WHERE Email = '{EscapeSoql(lead.Email)}' AND IsConverted = false ORDER BY CreatedDate DESC LIMIT 1";
        var found = await SendAsync(HttpMethod.Get, "query?q=" + Uri.EscapeDataString(soql), connection, null, "find lead", ct)
            .ConfigureAwait(false);
        string leadId;
        if (found?["records"] is JsonArray { Count: > 0 })
        {
            leadId = CrmHttp.RequireString(found, Vendor, "find lead", "records", "0", "Id");
            await SendAsync(HttpMethod.Patch, "sobjects/Lead/" + Uri.EscapeDataString(leadId), connection, fields, "update lead", ct)
                .ConfigureAwait(false);
        }
        else
        {
            var created = await SendAsync(HttpMethod.Post, "sobjects/Lead", connection, fields, "create lead", ct).ConfigureAwait(false);
            leadId = CrmHttp.RequireString(created, Vendor, "create lead", "id");
        }

        var task = new JsonObject
        {
            ["Subject"] = lead.NoteTitle,
            ["Description"] = lead.NoteBody,
            ["WhoId"] = leadId,
            ["Status"] = "Completed",
            ["ActivityDate"] = lead.At.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        };
        var taskCreated = await SendAsync(HttpMethod.Post, "sobjects/Task", connection, task, "create task", ct).ConfigureAwait(false);
        return new CrmUpsertResult(leadId, CrmHttp.RequireString(taskCreated, Vendor, "create task", "id"));
    }

    /// <summary>SOQL string literal escaping: backslash and single quote.</summary>
    public static string EscapeSoql(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var text = new StringBuilder(value.Length + 8);
        foreach (var c in value)
        {
            if (c is '\\' or '\'')
            {
                text.Append('\\');
            }

            text.Append(c);
        }

        return text.ToString();
    }

    private async Task<bool> ExistsAsync(CrmConnection connection, string fieldName, CancellationToken ct)
    {
        var developerName = fieldName[..^3];
        var soql = $"SELECT Id FROM CustomField WHERE TableEnumOrId = 'Lead' AND DeveloperName = '{EscapeSoql(developerName)}'";
        var found = await SendAsync(HttpMethod.Get, "tooling/query?q=" + Uri.EscapeDataString(soql), connection, null, "find field", ct)
            .ConfigureAwait(false);
        return found?["records"] is JsonArray { Count: > 0 };
    }

    private Task<JsonNode?> SendAsync(HttpMethod method, string relative, CrmConnection connection, JsonNode? body, string operation,
        CancellationToken ct)
    {
        var instance = CrmHosts.SalesforceInstance(connection.Setting(InstanceUrlKey));
        var uri = new Uri(instance, $"/services/data/{ApiVersion}/{relative}");
        return CrmHttp.SendAsync(http, CrmHttp.Json(method, uri, "Bearer", connection.AccessToken, body), Vendor, operation, ct);
    }
}
