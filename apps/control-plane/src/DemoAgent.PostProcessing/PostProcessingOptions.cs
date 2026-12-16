namespace DemoAgent.PostProcessing;

/// <summary>Configuration of PostProcessing (07-infra-config.md section 2, ADR 0019).</summary>
public sealed class PostProcessingOptions
{
    /// <summary>App role (RLS); every statement runs under the tenant of the SessionCompleted message.</summary>
    [ConfigurationKeyName("POSTGRES_CONNECTION")]
    public string? AppConnection { get; set; }

    [ConfigurationKeyName("RABBITMQ_URL")]
    public string? RabbitMqUrl { get; set; }

    /// <summary><c>provider/model-id</c>; PostProcessing supports <c>ollama/</c> and <c>openai/</c>.</summary>
    [ConfigurationKeyName("LLM_STRONG_MODEL")]
    public string StrongModel { get; set; } = "ollama/qwen3:8b";

    [ConfigurationKeyName("OLLAMA_BASE_URL")]
    public string OllamaBaseUrl { get; set; } = "http://ollama:11434";

    [ConfigurationKeyName("OPENAI_API_KEY")]
    public string? OpenAiApiKey { get; set; }

    [ConfigurationKeyName("BRIEF_LLM_TIMEOUT_SECONDS")]
    public int LlmTimeoutSeconds { get; set; } = 60;

    /// <summary>Mask emails and phone numbers (written and spoken) in the transcript sent to the brief model (ADR 0046).</summary>
    [ConfigurationKeyName("BRIEF_MASK_TRANSCRIPT")]
    public bool BriefMaskTranscript { get; set; } = true;

    /// <summary>Wait after SessionCompleted so the worker's last event batch is stored before the events are read.</summary>
    [ConfigurationKeyName("BRIEF_SETTLE_SECONDS")]
    public int SettleSeconds { get; set; } = 5;

    /// <summary>Root of the file object store; worker artefacts are under its <c>sessions</c> bucket folder.</summary>
    [ConfigurationKeyName("OBJECT_STORE_PATH")]
    public string ObjectStorePath { get; set; } = "run/objects";

    [ConfigurationKeyName("SECRET_STORE_PATH")]
    public string SecretStorePath { get; set; } = "/run/secrets/dev-vault.json";

    /// <summary><c>smtp://host:port</c> or <c>smtps://user:pass@host:port</c>; empty disables brief emails.</summary>
    [ConfigurationKeyName("SMTP_URL")]
    public string? SmtpUrl { get; set; }

    [ConfigurationKeyName("SMTP_FROM")]
    public string SmtpFrom { get; set; } = "Demo Agent <briefs@demoagent.local>";

    /// <summary>Base URL of the admin console, for the "open in console" link in briefs.</summary>
    [ConfigurationKeyName("ADMIN_CONSOLE_URL")]
    public string AdminConsoleUrl { get; set; } = "http://localhost:4200";

    /// <summary>Comma list of hosts a tenant's Slack incoming-webhook URL may point to (SSRF guard).</summary>
    [ConfigurationKeyName("SLACK_WEBHOOK_HOSTS")]
    public string SlackWebhookHosts { get; set; } = "hooks.slack.com";

    public IReadOnlyList<string> SlackHosts =>
        [.. SlackWebhookHosts.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
}
