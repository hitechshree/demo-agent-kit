using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace DemoAgent.Shared.Auth;

/// <summary>
/// The worker JWT of 03-api.md section 1: minted by the Orchestrator inside <c>AssignSession</c>, HS256 with
/// WORKER_TOKEN_SIGNING_KEY, claims <c>session_id</c>, <c>tenant_id</c>, <c>scope=worker</c>, valid for one session.
/// Shared so the issuer (Orchestrator) and the services the worker calls (Core.Api) agree on every parameter.
/// </summary>
public static class WorkerTokens
{
    public const string Issuer = "demoagent-orchestrator";
    public const string Audience = "demoagent-control-plane";
    public const string Scope = "worker";
    public const string ScopeClaim = "scope";
    public const string SessionClaim = "session_id";

    /// <summary>Set instead of <see cref="SessionClaim"/> in the token of a test job (ADR 0041).</summary>
    public const string JobClaim = "job_id";
    public const string TenantClaim = JwtSetup.TenantClaim;
    public const int MinKeyBytes = 32;

    public static SymmetricSecurityKey SigningKey(string? value)
    {
        ArgumentException.ThrowIfNullOrEmpty(value, "WORKER_TOKEN_SIGNING_KEY");
        var bytes = Encoding.UTF8.GetBytes(value);
        return bytes.Length < MinKeyBytes
            ? throw new ArgumentException($"WORKER_TOKEN_SIGNING_KEY must be at least {MinKeyBytes} bytes.", nameof(value))
            : new SymmetricSecurityKey(bytes);
    }

    /// <summary>Parameters that validate a worker token: HS256 only, issuer, audience and lifetime checked.</summary>
    public static TokenValidationParameters Validation(string? signingKey) => new()
    {
        ValidIssuer = Issuer,
        ValidAudience = Audience,
        IssuerSigningKey = SigningKey(signingKey),
        ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
        ClockSkew = TimeSpan.FromSeconds(30),
        NameClaimType = JwtSetup.SubjectClaim,
    };
}
