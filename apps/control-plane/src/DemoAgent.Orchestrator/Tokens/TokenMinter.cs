using System.Security.Claims;
using System.Text;
using DemoAgent.Shared.Auth;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace DemoAgent.Orchestrator.Tokens;

/// <summary>
/// LiveKit access tokens (HS256 with the LiveKit API key/secret; room <c>s_&lt;session_id&gt;</c>) and the worker
/// JWT of 03-api.md section 1 (HS256 with WORKER_TOKEN_SIGNING_KEY; claims session_id, tenant_id, scope=worker).
/// </summary>
public sealed class TokenMinter
{

    /// <summary>Visitor token lifetime (03-api.md section 4.1: 35 min).</summary>
    public static readonly TimeSpan VisitorTokenLifetime = TimeSpan.FromMinutes(35);

    /// <summary>Margin past the session cap for the agent and worker tokens (the ending phase takes up to 60 s).</summary>
    public static readonly TimeSpan SessionTokenMargin = TimeSpan.FromMinutes(10);

    private const int MinKeyBytes = 32;
    private static readonly string[] VisitorSources = ["microphone"];
    private static readonly string[] AgentSources = ["microphone", "camera", "screen_share", "screen_share_audio"];
    private readonly JsonWebTokenHandler _handler = new();
    private readonly string _liveKitKey;
    private readonly SymmetricSecurityKey _liveKitSecret;
    private readonly SymmetricSecurityKey _workerKey;
    private readonly TimeProvider _clock;

    public TokenMinter(string liveKitApiKey, string liveKitApiSecret, string workerSigningKey, TimeProvider clock)
    {
        ArgumentException.ThrowIfNullOrEmpty(liveKitApiKey);
        _liveKitKey = liveKitApiKey;
        _liveKitSecret = Key(liveKitApiSecret, "LIVEKIT_API_SECRET");
        _workerKey = WorkerTokens.SigningKey(workerSigningKey);
        _clock = clock;
    }

    public static string RoomFor(Guid sessionId) => "s_" + sessionId.ToString("N");

    /// <summary>
    /// The visitor may publish their microphone only and subscribe to the agent's tracks. Data publishing stays on for
    /// the widget's <c>chat</c> topic (06-frontend.md); the worker treats those packets as untrusted buyer input.
    /// </summary>
    public string VisitorToken(Guid sessionId, string identity) =>
        LiveKit(sessionId, identity, "Visitor", VisitorTokenLifetime, new Dictionary<string, object>
        {
            ["room"] = RoomFor(sessionId), ["roomJoin"] = true, ["canSubscribe"] = true, ["canPublish"] = true,
            ["canPublishData"] = true, ["canPublishSources"] = VisitorSources,
        });

    /// <summary>The agent publishes voice and the product screen, and is marked as an agent participant.</summary>
    public string AgentToken(Guid sessionId, string workerId, int maxMinutes) =>
        LiveKit(sessionId, "agent_" + workerId, "Agent", TimeSpan.FromMinutes(maxMinutes) + SessionTokenMargin,
            new Dictionary<string, object>
            {
                ["room"] = RoomFor(sessionId), ["roomJoin"] = true, ["canSubscribe"] = true, ["canPublish"] = true,
                ["canPublishData"] = true, ["agent"] = true,
                ["canPublishSources"] = AgentSources,
            });

    public string WorkerToken(Guid sessionId, Guid tenantId, string workerId, int maxMinutes)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        return _handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = WorkerTokens.Issuer,
            Audience = WorkerTokens.Audience,
            IssuedAt = now,
            NotBefore = now,
            Expires = now + TimeSpan.FromMinutes(maxMinutes) + SessionTokenMargin,
            Claims = new Dictionary<string, object>
            {
                ["sub"] = workerId, [WorkerTokens.SessionClaim] = sessionId.ToString(), [WorkerTokens.TenantClaim] = tenantId.ToString(),
                [WorkerTokens.ScopeClaim] = WorkerTokens.Scope,
            },
            SigningCredentials = new SigningCredentials(_workerKey, SecurityAlgorithms.HmacSha256),
        });
    }

    /// <summary>Lifetime of a test-job token (ADR 0041): the job times out in Core.Api after 5 minutes.</summary>
    public static readonly TimeSpan JobTokenLifetime = TimeSpan.FromMinutes(10);

    /// <summary>A worker JWT for one test job: <c>job_id</c> instead of <c>session_id</c>, so no session route accepts it.</summary>
    public string JobToken(Guid jobId, Guid tenantId, string workerId) =>
        JobJwt(jobId, tenantId, workerId, WorkerTokens.Scope, JobTokenLifetime);

    /// <summary>The job token of an explore worker (ADR 0043): <c>scope=explore</c>, one job of one tenant.</summary>
    public string ExploreToken(Guid jobId, Guid tenantId, string workerId) =>
        JobJwt(jobId, tenantId, workerId, WorkerTokens.ExploreScope, WorkerTokens.ExploreTokenLifetime);

    private string JobJwt(Guid jobId, Guid tenantId, string workerId, string scope, TimeSpan lifetime)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        return _handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = WorkerTokens.Issuer,
            Audience = WorkerTokens.Audience,
            IssuedAt = now,
            NotBefore = now,
            Expires = now + lifetime,
            Claims = new Dictionary<string, object>
            {
                ["sub"] = workerId, [WorkerTokens.JobClaim] = jobId.ToString(), [WorkerTokens.TenantClaim] = tenantId.ToString(),
                [WorkerTokens.ScopeClaim] = scope,
            },
            SigningCredentials = new SigningCredentials(_workerKey, SecurityAlgorithms.HmacSha256),
        });
    }

    private string LiveKit(Guid sessionId, string identity, string name, TimeSpan lifetime, Dictionary<string, object> video)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        return _handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = _liveKitKey,
            NotBefore = now,
            IssuedAt = now,
            Expires = now + lifetime,
            Subject = new ClaimsIdentity([new Claim("sub", identity)]),
            Claims = new Dictionary<string, object> { ["name"] = name, ["video"] = video, ["jti"] = Guid.NewGuid().ToString("N") },
            SigningCredentials = new SigningCredentials(_liveKitSecret, SecurityAlgorithms.HmacSha256),
        });
    }

    private static SymmetricSecurityKey Key(string value, string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(value, name);
        var bytes = Encoding.UTF8.GetBytes(value);
        return bytes.Length < MinKeyBytes
            ? throw new ArgumentException($"{name} must be at least {MinKeyBytes} bytes.", name)
            : new SymmetricSecurityKey(bytes);
    }
}
