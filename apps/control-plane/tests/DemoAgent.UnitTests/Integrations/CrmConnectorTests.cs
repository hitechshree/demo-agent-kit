extern alias integrations;

using System.Net;
using System.Text.Json.Nodes;
using integrations::DemoAgent.Integrations.Crm;

namespace DemoAgent.UnitTests.Integrations;

/// <summary>Request/response shapes of the vendor adapters, against a recording handler (no network).</summary>
public sealed class CrmConnectorTests
{
    private static readonly CrmLead Lead = new("priya@acme.com", "Priya", "Raman", "Acme", "acme.com", "CFO", "hot", "Send pricing",
        "AI demo", "AI demo brief (lead score: hot)\n\nWants reports.", new DateTimeOffset(2026, 12, 16, 9, 30, 0, TimeSpan.Zero));

    [Fact]
    public async Task HubSpot_upserts_by_email_links_company_and_adds_note()
    {
        var handler = new RecordingHandler()
            .On(HttpMethod.Post, "/crm/v3/objects/contacts/batch/upsert", HttpStatusCode.OK, """{"results":[{"id":"101"}]}""")
            .On(HttpMethod.Post, "/crm/v3/objects/companies/search", HttpStatusCode.OK, """{"results":[]}""")
            .On(HttpMethod.Post, "/crm/v3/objects/companies", HttpStatusCode.Created, """{"id":"900"}""")
            .On(HttpMethod.Put, "/associations/default/company/900", HttpStatusCode.OK, "{}")
            .On(HttpMethod.Post, "/crm/v3/objects/notes", HttpStatusCode.Created, """{"id":"555"}""");
        var connector = new HubSpotConnector(new HttpClient(handler));

        var result = await connector.UpsertLeadAsync(new CrmConnection("hubspot", "tok", []), Lead, default);

        Assert.Equal(new CrmUpsertResult("101", "555"), result);
        var upsert = handler.JsonOf("batch/upsert")["inputs"]![0]!;
        Assert.Equal("email", (string?)upsert["idProperty"]);
        Assert.Equal("priya@acme.com", (string?)upsert["id"]);
        var props = upsert["properties"]!;
        Assert.Equal("Priya", (string?)props["firstname"]);
        Assert.Equal("Raman", (string?)props["lastname"]);
        Assert.Equal("CFO", (string?)props["jobtitle"]);
        Assert.Equal("Acme", (string?)props["company"]);
        Assert.Equal("hot", (string?)props["demoagent_lead_score"]);
        Assert.Equal("Send pricing", (string?)props["demoagent_next_step"]);
        var company = JsonNode.Parse(handler.Requests.Single(r => r.Uri.AbsolutePath == "/crm/v3/objects/companies").Body!)!;
        Assert.Equal("acme.com", (string?)company["properties"]!["domain"]);
        var note = handler.JsonOf("/crm/v3/objects/notes");
        Assert.Equal(202, (int?)note["associations"]![0]!["types"]![0]!["associationTypeId"]);
        Assert.Equal("101", (string?)note["associations"]![0]!["to"]!["id"]);
        Assert.Equal("2026-12-16T09:30:00.000Z", (string?)note["properties"]!["hs_timestamp"]);
        Assert.All(handler.Requests, r => Assert.Equal("Bearer tok", r.Request.Headers.Authorization!.ToString()));
        Assert.All(handler.Requests, r => Assert.Equal("api.hubapi.com", r.Uri.Host));
    }

    [Fact]
    public async Task HubSpot_reuses_company_found_by_domain_and_skips_company_for_free_mail()
    {
        var handler = new RecordingHandler()
            .On(HttpMethod.Post, "batch/upsert", HttpStatusCode.OK, """{"results":[{"id":"7"}]}""")
            .On(HttpMethod.Post, "companies/search", HttpStatusCode.OK, """{"results":[{"id":"42"}]}""")
            .On(HttpMethod.Put, "/company/42", HttpStatusCode.OK, "{}")
            .On(HttpMethod.Post, "/notes", HttpStatusCode.Created, """{"id":"1"}""");
        var connector = new HubSpotConnector(new HttpClient(handler));
        await connector.UpsertLeadAsync(new CrmConnection("hubspot", "t", []), Lead, default);
        Assert.DoesNotContain(handler.Requests, r => r.Uri.AbsolutePath == "/crm/v3/objects/companies");

        handler.Requests.Clear();
        await connector.UpsertLeadAsync(new CrmConnection("hubspot", "t", []), Lead with { CompanyDomain = null }, default);
        Assert.DoesNotContain(handler.Requests, r => r.Uri.AbsolutePath.Contains("compan", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HubSpot_fields_treat_conflict_as_existing()
    {
        var handler = new RecordingHandler().On(HttpMethod.Post, "/crm/v3/properties/contacts", HttpStatusCode.Conflict, "{}");
        var result = await new HubSpotConnector(new HttpClient(handler)).EnsureFieldsAsync(new CrmConnection("hubspot", "t", []), default);
        Assert.True((bool)result[CrmFields.FieldsReady]!);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("demoagent_lead_score", (string?)JsonNode.Parse(handler.Requests[0].Body!)!["name"]);
        Assert.Equal("string", (string?)JsonNode.Parse(handler.Requests[1].Body!)!["type"]);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, CrmFailure.Auth)]
    [InlineData(HttpStatusCode.TooManyRequests, CrmFailure.Transient)]
    [InlineData(HttpStatusCode.BadGateway, CrmFailure.Transient)]
    [InlineData(HttpStatusCode.BadRequest, CrmFailure.Permanent)]
    public async Task Http_failures_are_classified_without_body(HttpStatusCode status, CrmFailure expected)
    {
        var handler = new RecordingHandler().On(HttpMethod.Post, "batch/upsert", status, """{"message":"priya@acme.com secret"}""");
        var ex = await Assert.ThrowsAsync<CrmException>(() =>
            new HubSpotConnector(new HttpClient(handler)).UpsertLeadAsync(new CrmConnection("hubspot", "t", []), Lead, default));
        Assert.Equal(expected, ex.Failure);
        Assert.Equal((int)status, ex.StatusCode);
        Assert.DoesNotContain("priya", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Network_error_is_transient_and_missing_member_is_permanent()
    {
        var throwing = new HttpClient(new ThrowingHandler());
        var ex = await Assert.ThrowsAsync<CrmException>(() =>
            new HubSpotConnector(throwing).UpsertLeadAsync(new CrmConnection("hubspot", "t", []), Lead, default));
        Assert.Equal(CrmFailure.Transient, ex.Failure);

        var handler = new RecordingHandler().On(HttpMethod.Post, "batch/upsert", HttpStatusCode.OK, """{"results":[]}""");
        var missing = await Assert.ThrowsAsync<CrmException>(() =>
            new HubSpotConnector(new HttpClient(handler)).UpsertLeadAsync(new CrmConnection("hubspot", "t", []), Lead, default));
        Assert.Equal(CrmFailure.Permanent, missing.Failure);

        var notJson = new RecordingHandler().On(HttpMethod.Post, "batch/upsert", HttpStatusCode.OK, "<html>");
        Assert.Equal(CrmFailure.Permanent, (await Assert.ThrowsAsync<CrmException>(() =>
            new HubSpotConnector(new HttpClient(notJson)).UpsertLeadAsync(new CrmConnection("hubspot", "t", []), Lead, default))).Failure);
    }

    [Fact]
    public async Task Salesforce_creates_lead_when_none_found_and_adds_task()
    {
        var handler = new RecordingHandler()
            .On(HttpMethod.Get, "/services/data/v62.0/query", HttpStatusCode.OK, """{"records":[]}""")
            .On(HttpMethod.Post, "/sobjects/Lead", HttpStatusCode.Created, """{"id":"00Q1"}""")
            .On(HttpMethod.Post, "/sobjects/Task", HttpStatusCode.Created, """{"id":"00T1"}""");
        var connection = new CrmConnection("salesforce", "tok", new JsonObject { ["instance_url"] = "https://acme.my.salesforce.com" });

        var result = await new SalesforceConnector(new HttpClient(handler)).UpsertLeadAsync(connection, Lead, default);

        Assert.Equal(new CrmUpsertResult("00Q1", "00T1"), result);
        var query = Uri.UnescapeDataString(handler.Requests[0].Uri.Query);
        Assert.Contains("Email = 'priya@acme.com'", query, StringComparison.Ordinal);
        var lead = handler.JsonOf("/sobjects/Lead");
        Assert.Equal("Raman", (string?)lead["LastName"]);
        Assert.Equal("Priya", (string?)lead["FirstName"]);
        Assert.Equal("Acme", (string?)lead["Company"]);
        Assert.Equal("CFO", (string?)lead["Title"]);
        Assert.Equal("hot", (string?)lead["DemoAgent_Lead_Score__c"]);
        Assert.Equal("Send pricing", (string?)lead["DemoAgent_Next_Step__c"]);
        var task = handler.JsonOf("/sobjects/Task");
        Assert.Equal("AI demo", (string?)task["Subject"]);
        Assert.Equal("00Q1", (string?)task["WhoId"]);
        Assert.Equal("2026-12-16", (string?)task["ActivityDate"]);
        Assert.All(handler.Requests, r => Assert.Equal("acme.my.salesforce.com", r.Uri.Host));
    }

    [Fact]
    public async Task Salesforce_updates_existing_lead_and_escapes_soql()
    {
        var handler = new RecordingHandler()
            .On(HttpMethod.Get, "/query", HttpStatusCode.OK, """{"records":[{"Id":"00Q9"}]}""")
            .On(HttpMethod.Patch, "/sobjects/Lead/00Q9", HttpStatusCode.NoContent)
            .On(HttpMethod.Post, "/sobjects/Task", HttpStatusCode.Created, """{"id":"00T2"}""");
        var connection = new CrmConnection("salesforce", "tok", new JsonObject { ["instance_url"] = "https://acme.my.salesforce.com" });
        var single = Lead with { Email = "o'neil@acme.com", FirstName = "Cher", LastName = null, Company = null, Title = null, NextStep = null };

        var result = await new SalesforceConnector(new HttpClient(handler)).UpsertLeadAsync(connection, single, default);

        Assert.Equal("00Q9", result.RecordId);
        Assert.Contains(@"o\'neil@acme.com", Uri.UnescapeDataString(handler.Requests[0].Uri.Query), StringComparison.Ordinal);
        var patch = handler.JsonOf("/sobjects/Lead/00Q9");
        Assert.Equal("Cher", (string?)patch["LastName"]);
        Assert.Null(patch["FirstName"]);
        Assert.Equal("acme.com", (string?)patch["Company"]);
        Assert.Equal(@"a\\b\'c", SalesforceConnector.EscapeSoql(@"a\b'c"));
    }

    [Fact]
    public async Task Salesforce_fields_are_created_only_when_missing()
    {
        var handler = new RecordingHandler()
            .OnceThen(HttpMethod.Get, "/tooling/query", (HttpStatusCode.OK, """{"records":[{"Id":"x"}]}"""), (HttpStatusCode.OK, """{"records":[]}"""))
            .On(HttpMethod.Post, "/tooling/sobjects/CustomField", HttpStatusCode.Created, """{"id":"f1"}""");
        var connection = new CrmConnection("salesforce", "tok", new JsonObject { ["instance_url"] = "https://acme.my.salesforce.com" });

        var result = await new SalesforceConnector(new HttpClient(handler)).EnsureFieldsAsync(connection, default);

        Assert.True((bool)result[CrmFields.FieldsReady]!);
        var created = Assert.Single(handler.Requests, r => r.Method == HttpMethod.Post);
        Assert.Equal("Lead.DemoAgent_Next_Step__c", (string?)JsonNode.Parse(created.Body!)!["FullName"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("http://acme.my.salesforce.com")]
    [InlineData("https://evil.example.com")]
    [InlineData("https://acme.my.salesforce.com.evil.io")]
    public async Task Salesforce_refuses_instance_urls_outside_salesforce(string? instance)
    {
        var handler = new RecordingHandler();
        var connection = new CrmConnection("salesforce", "tok", new JsonObject { ["instance_url"] = instance });
        var ex = await Assert.ThrowsAsync<CrmException>(() =>
            new SalesforceConnector(new HttpClient(handler)).UpsertLeadAsync(connection, Lead, default));
        Assert.Equal(CrmFailure.Permanent, ex.Failure);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Zoho_upserts_with_duplicate_check_and_adds_note()
    {
        var handler = new RecordingHandler()
            .On(HttpMethod.Post, "/crm/v6/Leads/upsert", HttpStatusCode.OK, """{"data":[{"status":"success","details":{"id":"z1"}}]}""")
            .On(HttpMethod.Post, "/crm/v6/Leads/z1/Notes", HttpStatusCode.Created, """{"data":[{"details":{"id":"n1"}}]}""");
        var connection = new CrmConnection("zoho", "tok", new JsonObject
        {
            ["api_domain"] = "https://www.zohoapis.eu", [CrmFields.LeadScoreField] = "DemoAgent_Lead_Score1",
        });

        var result = await new ZohoConnector(new HttpClient(handler)).UpsertLeadAsync(connection, Lead, default);

        Assert.Equal(new CrmUpsertResult("z1", "n1"), result);
        var body = handler.JsonOf("Leads/upsert");
        Assert.Equal("Email", (string?)body["duplicate_check_fields"]![0]);
        var record = body["data"]![0]!;
        Assert.Equal("Raman", (string?)record["Last_Name"]);
        Assert.Equal("CFO", (string?)record["Designation"]);
        Assert.Equal("hot", (string?)record["DemoAgent_Lead_Score1"]);
        Assert.Equal("Send pricing", (string?)record["DemoAgent_Next_Step"]);
        Assert.Equal("Zoho-oauthtoken tok", handler.Requests[0].Request.Headers.Authorization!.ToString());
        Assert.Equal("www.zohoapis.eu", handler.Requests[0].Uri.Host);
    }

    [Fact]
    public async Task Zoho_record_error_is_permanent()
    {
        var handler = new RecordingHandler()
            .On(HttpMethod.Post, "Leads/upsert", HttpStatusCode.OK, """{"data":[{"status":"error","code":"INVALID_DATA"}]}""");
        var connection = new CrmConnection("zoho", "tok", new JsonObject { ["api_domain"] = "https://www.zohoapis.com" });
        var ex = await Assert.ThrowsAsync<CrmException>(() => new ZohoConnector(new HttpClient(handler)).UpsertLeadAsync(connection, Lead, default));
        Assert.Equal(CrmFailure.Permanent, ex.Failure);
    }

    [Fact]
    public async Task Zoho_fields_reuse_existing_labels_and_store_generated_names()
    {
        var handler = new RecordingHandler()
            .On(HttpMethod.Get, "settings/fields", HttpStatusCode.OK,
                """{"fields":[{"field_label":"DemoAgent Lead Score","api_name":"DemoAgent_Lead_Score"}]}""")
            .On(HttpMethod.Post, "settings/fields", HttpStatusCode.Created, """{"fields":[{"details":{"api_name":"DemoAgent_Next_Step7"}}]}""");
        var connection = new CrmConnection("zoho", "tok", new JsonObject { ["api_domain"] = "https://www.zohoapis.in" });

        var result = await new ZohoConnector(new HttpClient(handler)).EnsureFieldsAsync(connection, default);

        Assert.Equal("DemoAgent_Lead_Score", (string?)result[CrmFields.LeadScoreField]);
        Assert.Equal("DemoAgent_Next_Step7", (string?)result[CrmFields.NextStepField]);
        Assert.Single(handler.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Freshsales_upserts_contact_with_token_header_and_adds_note()
    {
        var handler = new RecordingHandler()
            .On(HttpMethod.Post, "/crm/sales/api/contacts/upsert", HttpStatusCode.OK, """{"contact":{"id":3001}}""")
            .On(HttpMethod.Post, "/crm/sales/api/notes", HttpStatusCode.Created, """{"note":{"id":77}}""");
        var connection = new CrmConnection("freshsales", "key123", new JsonObject
        {
            ["domain"] = "acme", [CrmFields.MissingFields] = new JsonArray("cf_demoagent_next_step"),
        });

        var result = await new FreshsalesConnector(new HttpClient(handler)).UpsertLeadAsync(connection, Lead, default);

        Assert.Equal(new CrmUpsertResult("3001", "77"), result);
        var body = handler.JsonOf("contacts/upsert");
        Assert.Equal("priya@acme.com", (string?)body["unique_identifier"]!["emails"]);
        Assert.Equal("hot", (string?)body["contact"]!["custom_field"]!["cf_demoagent_lead_score"]);
        Assert.Null(body["contact"]!["custom_field"]!["cf_demoagent_next_step"]);
        Assert.Equal("3001", (string?)handler.JsonOf("api/notes")["note"]!["targetable_id"]);
        Assert.Equal("Token token=key123", handler.Requests[0].Request.Headers.Authorization!.ToString());
        Assert.Equal("acme.myfreshworks.com", handler.Requests[0].Uri.Host);
    }

    [Fact]
    public async Task Freshsales_reports_missing_custom_fields()
    {
        var handler = new RecordingHandler().On(HttpMethod.Get, "settings/contacts/fields", HttpStatusCode.OK,
            """{"fields":[{"name":"cf_demoagent_lead_score"},{"name":"email"}]}""");
        var result = await new FreshsalesConnector(new HttpClient(handler))
            .EnsureFieldsAsync(new CrmConnection("freshsales", "k", new JsonObject { ["domain"] = "acme" }), default);
        Assert.False((bool)result[CrmFields.FieldsReady]!);
        Assert.Equal("cf_demoagent_next_step", (string?)result[CrmFields.MissingFields]![0]);
    }

    [Theory]
    [InlineData("https://accounts.zoho.eu", true)]
    [InlineData("https://accounts.zoho.com.au", true)]
    [InlineData("https://accounts.zoho.evil.com", false)]
    [InlineData("http://accounts.zoho.com", false)]
    [InlineData("https://user@accounts.zoho.com", false)]
    [InlineData(null, false)]
    public void Zoho_accounts_server_must_be_zoho(string? url, bool ok) => Assert.Equal(ok, CrmHosts.IsZohoAccountsServer(url));

    [Theory]
    [InlineData("Acme")]
    [InlineData("-acme")]
    [InlineData("acme.evil")]
    [InlineData("")]
    public void Freshsales_domain_must_be_an_alias(string domain) =>
        Assert.Throws<CrmException>(() => CrmHosts.FreshsalesBase(domain));

    [Fact]
    public void Zoho_api_domain_must_be_zohoapis() =>
        Assert.Throws<CrmException>(() => CrmHosts.ZohoApiDomain("https://www.zohoapis.com.evil.io"));

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("down");
    }
}
