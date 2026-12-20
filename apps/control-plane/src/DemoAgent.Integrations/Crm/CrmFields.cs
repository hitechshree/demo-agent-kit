namespace DemoAgent.Integrations.Crm;

/// <summary>Names of the DemoAgent custom properties/fields per CRM (03-api.md section 6).</summary>
public static class CrmFields
{
    public const string HubSpotLeadScore = "demoagent_lead_score";
    public const string HubSpotNextStep = "demoagent_next_step";
    public const string SalesforceLeadScore = "DemoAgent_Lead_Score__c";
    public const string SalesforceNextStep = "DemoAgent_Next_Step__c";
    public const string ZohoLeadScoreLabel = "DemoAgent Lead Score";
    public const string ZohoNextStepLabel = "DemoAgent Next Step";
    public const string ZohoLeadScoreDefault = "DemoAgent_Lead_Score";
    public const string ZohoNextStepDefault = "DemoAgent_Next_Step";
    public const string FreshsalesLeadScore = "cf_demoagent_lead_score";
    public const string FreshsalesNextStep = "cf_demoagent_next_step";

    /// <summary>Config keys stored on the integration.</summary>
    public const string FieldsReady = "fields_ready";
    public const string LeadScoreField = "lead_score_field";
    public const string NextStepField = "next_step_field";
    public const string MissingFields = "missing_fields";

    /// <summary>Longest next-step text written to a CRM field (Salesforce Text(255)).</summary>
    public const int NextStepMaxLength = 255;
}
