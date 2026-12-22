using Microsoft.Extensions.Configuration;

namespace DemoAgent.Gateway;

/// <summary>Upstream addresses and limits (07-infra-config.md). Defaults match docker-compose service names.</summary>
public sealed class GatewayOptions
{
    [ConfigurationKeyName("CORE_API_URL")]
    public string CoreApiUrl { get; set; } = "http://core-api:8080";

    [ConfigurationKeyName("MEETINGS_URL")]
    public string MeetingsUrl { get; set; } = "http://meetings:8080";

    [ConfigurationKeyName("INTEGRATIONS_URL")]
    public string IntegrationsUrl { get; set; } = "http://integrations:8080";

    [ConfigurationKeyName("STAGE_URL")]
    public string StageUrl { get; set; } = "http://stage:80";

    /// <summary>Where <c>/widget/*</c> (widget.js and its app bundle) is served from; the stage nginx by default.</summary>
    [ConfigurationKeyName("WIDGET_ASSETS_URL")]
    public string? WidgetAssetsUrl { get; set; }

    [ConfigurationKeyName("REDIS_URL")]
    public string? RedisUrl { get; set; }

    [ConfigurationKeyName("WIDGET_RATE_LIMIT_PER_HOUR")]
    public int WidgetRateLimitPerHour { get; set; } = 10;

    /// <summary>Widget "Join my meeting instead" requests per client address per day (ADR 0034).</summary>
    [ConfigurationKeyName("WIDGET_MEETING_RATE_LIMIT_PER_DAY")]
    public int WidgetMeetingRateLimitPerDay { get; set; } = 5;

    [ConfigurationKeyName("ADMIN_RATE_LIMIT_PER_MINUTE")]
    public int AdminRateLimitPerMinute { get; set; } = 600;

    [ConfigurationKeyName("WEBHOOK_RATE_LIMIT_PER_SECOND")]
    public int WebhookRateLimitPerSecond { get; set; } = 100;

    /// <summary>Inbound webhook calls per client address (IPv6 by /64) per provider per second, checked first (ADR 0046).</summary>
    [ConfigurationKeyName("WEBHOOK_CLIENT_RATE_LIMIT_PER_SECOND")]
    public int WebhookClientRateLimitPerSecond { get; set; } = 50;

    /// <summary>Calls per second, per provider, without the provider's signature headers (all addresses share it).</summary>
    [ConfigurationKeyName("WEBHOOK_UNSIGNED_RATE_LIMIT_PER_SECOND")]
    public int WebhookUnsignedRateLimitPerSecond { get; set; } = 5;

    /// <summary>Requests per client address per minute on any route, before authentication.</summary>
    [ConfigurationKeyName("CLIENT_RATE_LIMIT_PER_MINUTE")]
    public int ClientRateLimitPerMinute { get; set; } = 600;

    /// <summary>Webhook providers with their own bucket; any other name shares the "other" bucket.</summary>
    [ConfigurationKeyName("WEBHOOK_PROVIDERS")]
    public string WebhookProviders { get; set; } = "meeting-provider,hubspot,salesforce,slack,google,microsoft";

    public IReadOnlySet<string> WebhookProviderSet =>
        WebhookProviders.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);

    /// <summary>Comma-separated CIDRs of load balancers in front of the Gateway whose X-Forwarded-For is trusted.</summary>
    [ConfigurationKeyName("GATEWAY_TRUSTED_PROXIES")]
    public string? TrustedProxies { get; set; }

    [ConfigurationKeyName("IP_HASH_KEY")]
    public string? IpHashKey { get; set; }
}
