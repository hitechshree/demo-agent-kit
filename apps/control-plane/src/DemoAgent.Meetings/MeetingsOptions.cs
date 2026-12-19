namespace DemoAgent.Meetings;

/// <summary>Configuration of the Meetings service (07-infra-config.md section 2).</summary>
public sealed class MeetingsOptions
{
    public const int DefaultWaitingRoomTimeoutMinutes = 10;

    [ConfigurationKeyName("POSTGRES_CONNECTION")]
    public string? AppConnection { get; set; }

    /// <summary>BYPASSRLS role: webhook tenant lookup and the cross-tenant sweeps only (ADR 0024).</summary>
    [ConfigurationKeyName("POSTGRES_OPS_CONNECTION")]
    public string? OpsConnection { get; set; }

    [ConfigurationKeyName("REDIS_URL")]
    public string? RedisUrl { get; set; }

    [ConfigurationKeyName("RABBITMQ_URL")]
    public string? RabbitMqUrl { get; set; }

    /// <summary>Empty: the fake transport is used and no real bot ever joins (ADR 0004).</summary>
    [ConfigurationKeyName("RECALL_API_KEY")]
    public string? RecallApiKey { get; set; }

    /// <summary>Recall.ai region, for example <c>us-east-1</c> (base URL https://&lt;region&gt;.recall.ai).</summary>
    [ConfigurationKeyName("RECALL_REGION")]
    public string? RecallRegion { get; set; }

    /// <summary>Workspace verification secret (<c>whsec_...</c>) for inbound provider webhooks.</summary>
    [ConfigurationKeyName("RECALL_WEBHOOK_SECRET")]
    public string? RecallWebhookSecret { get; set; }

    [ConfigurationKeyName("WAITING_ROOM_TIMEOUT_MIN")]
    public int WaitingRoomTimeoutMinutes { get; set; } = DefaultWaitingRoomTimeoutMinutes;

    [ConfigurationKeyName("PUBLIC_BASE_URL")]
    public string PublicBaseUrl { get; set; } = "http://localhost:8080";

    [ConfigurationKeyName("SECRET_STORE_PATH")]
    public string? SecretStorePath { get; set; }

    // ----- Entry points (task 2.5, ADR 0034) -----

    /// <summary>Slack app signing secret for <c>/demo-agent</c>; empty: the command endpoint answers 503.</summary>
    [ConfigurationKeyName("SLACK_SIGNING_SECRET")]
    public string? SlackSigningSecret { get; set; }

    /// <summary>Hosts a Slack response_url may point to.</summary>
    [ConfigurationKeyName("SLACK_WEBHOOK_HOSTS")]
    public string? SlackWebhookHosts { get; set; }

    /// <summary>Domain of the default agent invite address <c>demo@&lt;tenant-slug&gt;.&lt;domain&gt;</c>; empty: none.</summary>
    [ConfigurationKeyName("MEETING_AGENT_EMAIL_DOMAIN")]
    public string? MeetingAgentEmailDomain { get; set; }

    /// <summary>The admin console; calendar OAuth redirects to <c>&lt;url&gt;/meetings/calendar/callback</c>.</summary>
    [ConfigurationKeyName("ADMIN_CONSOLE_URL")]
    public string AdminConsoleUrl { get; set; } = "http://localhost:4200";

    [ConfigurationKeyName("GOOGLE_OAUTH_CLIENT_ID")]
    public string? GoogleClientId { get; set; }

    [ConfigurationKeyName("GOOGLE_OAUTH_CLIENT_SECRET")]
    public string? GoogleClientSecret { get; set; }

    [ConfigurationKeyName("MICROSOFT_OAUTH_CLIENT_ID")]
    public string? MicrosoftClientId { get; set; }

    [ConfigurationKeyName("MICROSOFT_OAUTH_CLIENT_SECRET")]
    public string? MicrosoftClientSecret { get; set; }

    /// <summary>Entra ID tenant for the Microsoft authorize/token endpoints (<c>common</c> = any work or personal account).</summary>
    [ConfigurationKeyName("MICROSOFT_OAUTH_TENANT")]
    public string MicrosoftTenant { get; set; } = "common";

    [ConfigurationKeyName("CALENDAR_POLL_INTERVAL_MIN")]
    public int CalendarPollIntervalMinutes { get; set; } = 5;

    [ConfigurationKeyName("CALENDAR_LOOKAHEAD_HOURS")]
    public int CalendarLookaheadHours { get; set; } = 24;

    public Uri CalendarRedirectUri => new(AdminConsoleUrl.TrimEnd('/') + "/meetings/calendar/callback");

    public TimeSpan WaitingRoomTimeout => TimeSpan.FromMinutes(WaitingRoomTimeoutMinutes);

    public bool UsesFakeTransport => string.IsNullOrWhiteSpace(RecallApiKey);
}
