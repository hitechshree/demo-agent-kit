namespace DemoAgent.Orchestrator;

/// <summary>Configuration of the Orchestrator (07-infra-config.md section 2).</summary>
public sealed class OrchestratorOptions
{
    [ConfigurationKeyName("REGION")]
    public string Region { get; set; } = "in";

    [ConfigurationKeyName("REDIS_URL")]
    public string? RedisUrl { get; set; }

    [ConfigurationKeyName("RABBITMQ_URL")]
    public string? RabbitMqUrl { get; set; }

    [ConfigurationKeyName("POSTGRES_OPS_CONNECTION")]
    public string? OpsConnection { get; set; }

    /// <summary>LiveKit address the worker connects to (internal network).</summary>
    [ConfigurationKeyName("LIVEKIT_URL")]
    public string LiveKitUrl { get; set; } = "ws://livekit:7880";

    /// <summary>LiveKit address the visitor's browser connects to; defaults to LIVEKIT_URL.</summary>
    [ConfigurationKeyName("LIVEKIT_PUBLIC_URL")]
    public string? LiveKitPublicUrl { get; set; }

    [ConfigurationKeyName("LIVEKIT_API_KEY")]
    public string? LiveKitApiKey { get; set; }

    [ConfigurationKeyName("LIVEKIT_API_SECRET")]
    public string? LiveKitApiSecret { get; set; }

    [ConfigurationKeyName("WORKER_TOKEN_SIGNING_KEY")]
    public string? WorkerTokenSigningKey { get; set; }

    /// <summary>Bearer token Core.Api sends to the internal assignment API.</summary>
    [ConfigurationKeyName("ORCHESTRATOR_API_TOKEN")]
    public string? ApiToken { get; set; }

    [ConfigurationKeyName("ASSIGN_TIMEOUT_MS")]
    public int AssignTimeoutMs { get; set; } = 3000;

    [ConfigurationKeyName("SESSION_IDLE_SECONDS")]
    public int SessionIdleSeconds { get; set; } = 180;

    [ConfigurationKeyName("LLM_FAST_MODEL")]
    public string FastModel { get; set; } = "ollama/qwen3:4b";

    [ConfigurationKeyName("LLM_STRONG_MODEL")]
    public string StrongModel { get; set; } = "ollama/qwen3:8b";

    public string VisitorLiveKitUrl => string.IsNullOrWhiteSpace(LiveKitPublicUrl) ? LiveKitUrl : LiveKitPublicUrl;
}
