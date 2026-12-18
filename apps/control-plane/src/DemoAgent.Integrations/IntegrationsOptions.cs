namespace DemoAgent.Integrations;

/// <summary>Settings of the Integrations service (environment variables, docs/build/07-infra-config.md).</summary>
public sealed class IntegrationsOptions
{
    [ConfigurationKeyName("POSTGRES_CONNECTION")]
    public string? AppConnection { get; set; }

    /// <summary>BYPASSRLS role, used only by <see cref="Data.PostgresOpsQueries"/> (OAuth state, due webhook claims).</summary>
    [ConfigurationKeyName("POSTGRES_OPS_CONNECTION")]
    public string? OpsConnection { get; set; }

    [ConfigurationKeyName("RABBITMQ_URL")]
    public string? RabbitMqUrl { get; set; }

    [ConfigurationKeyName("SECRET_STORE_PATH")]
    public string SecretStorePath { get; set; } = "/run/secrets/dev-vault.json";

    [ConfigurationKeyName("PUBLIC_BASE_URL")]
    public string PublicBaseUrl { get; set; } = "http://localhost:8080";

    [ConfigurationKeyName("ADMIN_CONSOLE_URL")]
    public string AdminConsoleUrl { get; set; } = "http://localhost:4200";

    /// <summary><c>fake</c> (in-memory CRMs and OAuth, local/dev/test only) or <c>live</c> (vendor HTTP adapters).</summary>
    [ConfigurationKeyName("CRM_CONNECTORS")]
    public string CrmConnectors { get; set; } = "fake";

    [ConfigurationKeyName("HUBSPOT_CLIENT_ID")]
    public string? HubSpotClientId { get; set; }

    [ConfigurationKeyName("HUBSPOT_CLIENT_SECRET")]
    public string? HubSpotClientSecret { get; set; }

    [ConfigurationKeyName("SALESFORCE_CLIENT_ID")]
    public string? SalesforceClientId { get; set; }

    [ConfigurationKeyName("SALESFORCE_CLIENT_SECRET")]
    public string? SalesforceClientSecret { get; set; }

    [ConfigurationKeyName("SALESFORCE_LOGIN_URL")]
    public string SalesforceLoginUrl { get; set; } = "https://login.salesforce.com";

    [ConfigurationKeyName("ZOHO_CLIENT_ID")]
    public string? ZohoClientId { get; set; }

    [ConfigurationKeyName("ZOHO_CLIENT_SECRET")]
    public string? ZohoClientSecret { get; set; }

    [ConfigurationKeyName("ZOHO_ACCOUNTS_URL")]
    public string ZohoAccountsUrl { get; set; } = "https://accounts.zoho.com";

    /// <summary>Delay before the first CRM retry; Polly doubles it with jitter (3 tries in all, 03-api.md section 6).</summary>
    [ConfigurationKeyName("CRM_RETRY_BASE_DELAY_MS")]
    public int CrmRetryBaseDelayMs { get; set; } = 2000;

    [ConfigurationKeyName("CRM_HTTP_TIMEOUT_SECONDS")]
    public int CrmHttpTimeoutSeconds { get; set; } = 20;

    [ConfigurationKeyName("WEBHOOK_POLL_SECONDS")]
    public int WebhookPollSeconds { get; set; } = 5;

    [ConfigurationKeyName("WEBHOOK_TIMEOUT_SECONDS")]
    public int WebhookTimeoutSeconds { get; set; } = 10;

    /// <summary>Allow http and private addresses as webhook targets. Honoured only in local, dev and test.</summary>
    [ConfigurationKeyName("WEBHOOK_ALLOW_PRIVATE_TARGETS")]
    public bool WebhookAllowPrivateTargets { get; set; }

    public Uri SalesforceLogin => new(SalesforceLoginUrl);

    public Uri ZohoAccounts => new(ZohoAccountsUrl);

    public bool FakeConnectors => string.Equals(CrmConnectors, "fake", StringComparison.OrdinalIgnoreCase);

    /// <summary>The client id and secret of an OAuth CRM, or nulls when not configured.</summary>
    public (string? Id, string? Secret) Client(string type) => type switch
    {
        "hubspot" => (HubSpotClientId, HubSpotClientSecret),
        "salesforce" => (SalesforceClientId, SalesforceClientSecret),
        "zoho" => (ZohoClientId, ZohoClientSecret),
        _ => (null, null),
    };
}
