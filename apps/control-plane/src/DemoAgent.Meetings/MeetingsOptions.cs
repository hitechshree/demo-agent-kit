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

    public TimeSpan WaitingRoomTimeout => TimeSpan.FromMinutes(WaitingRoomTimeoutMinutes);

    public bool UsesFakeTransport => string.IsNullOrWhiteSpace(RecallApiKey);
}
