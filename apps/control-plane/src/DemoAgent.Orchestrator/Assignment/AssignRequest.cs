namespace DemoAgent.Orchestrator.Assignment;

/// <summary>
/// Core.Api's request for a worker (internal API, snake_case JSON). Core.Api fills it from the session it has just
/// recorded under the validated tenant; the Orchestrator copies it into <c>AssignSession</c>. <c>UrlAllowlist</c> is the
/// target app's allowlist, granted to the session on the egress proxy (ADR 0044); without it no grant is written.
/// </summary>
public sealed record AssignRequest(
    Guid SessionId,
    Guid TenantId,
    string Region,
    Guid AppId,
    Guid MapVersionId,
    Guid PersonaId,
    string Channel,
    string Language,
    AssignVisitor Visitor,
    int MaxMinutes,
    string CredentialRef,
    IReadOnlyDictionary<string, bool>? FeatureFlags = null,
    IReadOnlyList<string>? UrlAllowlist = null);
