using DemoAgent.Shared.Http;
using DemoAgent.Core.Api.Sessions;
using DemoAgent.Shared.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Core.Api.Services;
using DemoAgent.Shared.Tenancy;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Endpoints;

internal sealed record SessionVisitor(string? Name, string? Email, string? Company);

internal sealed record CreateSessionRequest(
    Guid? AppId, string Channel, string? LinkToken, SessionVisitor? Visitor, string? Language, string? PageUrl,
    Dictionary<string, string>? Utm);

internal sealed record SessionPersona(string Name, string? AvatarUrl, string[] Languages);

internal sealed record CreateSessionResponse(
    Guid SessionId, string LivekitUrl, string Token, SessionPersona Persona, int MaxMinutes);

internal sealed class CreateSessionRequestValidator : AbstractValidator<CreateSessionRequest>
{
    public CreateSessionRequestValidator()
    {
        RuleLevelCascadeMode = CascadeMode.Stop;
        RuleFor(r => r.Channel).Must(c => c is "widget" or "link").WithMessage("channel must be widget or link.");
        RuleFor(r => r.AppId).NotEmpty().When(r => r.Channel == "widget");
        RuleFor(r => r.LinkToken).NotEmpty().MaximumLength(100).When(r => r.Channel == "link");
        RuleFor(r => r.LinkToken).Null().When(r => r.Channel == "widget");
        RuleFor(r => r.Language).Matches(Validation.LanguagePattern);
        RuleFor(r => r.PageUrl).MaximumLength(2000).Must(u => Validation.IsHttpUrl(u!)).When(r => r.PageUrl is not null)
            .WithMessage("page_url must be an http(s) URL.");
        RuleFor(r => r.Utm).Must(u => u is null || (u.Count <= 10 && u.All(kv => kv.Key.Length <= 40 && kv.Value.Length <= 200)))
            .WithMessage("utm allows up to 10 short string values.");
        RuleFor(r => r.Visitor!.Name).MaximumLength(120).When(r => r.Visitor is not null);
        RuleFor(r => r.Visitor!.Email).EmailAddress().MaximumLength(320).When(r => r.Visitor is not null);
        RuleFor(r => r.Visitor!.Company).MaximumLength(200).When(r => r.Visitor is not null);
    }
}

/// <summary>
/// POST /v1/sessions (03-api.md 4.1), called by the widget (publishable key + Origin) or a share link (link token).
/// The tenant comes from the key or the token, resolved server-side, never from the body (ADR 0012).
/// </summary>
internal static partial class SessionCreateEndpoint
{
    public const string WidgetKeyHeader = "X-Widget-Key";
    public const string RateLimitPolicy = "session-create";
    /// <summary>
    /// Outlasts the Orchestrator's own wait (ASSIGN_TIMEOUT_MS, 3 s, plus up to 2 s to send AssignSession), so Core.Api
    /// does not give up on a session the Orchestrator has just handed to a worker (ADR 0014).
    /// </summary>
    public static readonly TimeSpan AssignTimeout = TimeSpan.FromSeconds(6);

    public static RouteHandlerBuilder MapCreateSession(this RouteGroupBuilder v1) =>
        v1.MapPost("/sessions", CreateAsync).WithTags("Sessions").AllowAnonymous().RequireRateLimiting(RateLimitPolicy)
            .AddEndpointFilter<ValidationFilter<CreateSessionRequest>>();

    private sealed record Caller(Guid TenantId, Guid AppId, Guid? LinkId, JsonDocument? Prefill);

    private static async Task<IResult> CreateAsync(CreateSessionRequest body, HttpContext http, DemoAgentDb db,
        TenantContext tenant, WidgetKeyResolver widgetKeys, OpsDataSource ops, IWorkerAssigner workers, IpHasher ipHasher,
        ConcurrencyLimits limits, CaptchaPolicy captcha,
        ILoggerFactory loggers, CancellationToken ct)
    {
        var caller = body.Channel == "widget"
            ? await FromWidgetAsync(http, body, widgetKeys, ct).ConfigureAwait(false)
            : await FromLinkAsync(body, ops, ct).ConfigureAwait(false);
        if (tenant.TenantId is { } signedIn && signedIn != caller.TenantId)
        {
            // An admin token of another tenant sent along with this tenant's key or link.
            throw ApiException.Forbidden("The signed-in tenant does not own this widget key or link.");
        }

        tenant.Set(caller.TenantId);

        var app = await db.TargetApps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == caller.AppId, ct).ConfigureAwait(false)
            ?? throw ApiException.NotFound("Target app");
        var map = await db.ProductMaps.AsNoTracking().FirstOrDefaultAsync(m => m.AppId == app.Id && m.Status == "published", ct)
            .ConfigureAwait(false) ?? throw NotReady("The app has no published map.");
        var persona = await db.Personas.AsNoTracking().OrderBy(p => p.CreatedAt).FirstOrDefaultAsync(ct).ConfigureAwait(false)
            ?? throw NotReady("The tenant has no persona.");
        var tenantRow = await db.Tenants.AsNoTracking().SingleAsync(t => t.Id == caller.TenantId, ct).ConfigureAwait(false);
        await CheckQuotaAsync(db, tenantRow, ct).ConfigureAwait(false);
        if (body.Channel == "widget")
        {
            await CheckCaptchaAsync(http, db, ipHasher.Hash(http.Connection.RemoteIpAddress), captcha, ct).ConfigureAwait(false);
        }

        var language = body.Language ?? persona.DefaultLanguage;
        var session = await RecordRequestAsync(http, db, caller, body, app, map, persona, tenantRow, language, ipHasher, limits, ct)
            .ConfigureAwait(false);

        WorkerAssignment? assignment;
        try
        {
            var visitor = session.VisitorId is { } visitorId
                ? await db.Visitors.AsNoTracking().Where(v => v.Id == visitorId)
                    .Select(v => new WorkerVisitor(v.Id, v.Name, v.Email, v.Company)).FirstOrDefaultAsync(ct).ConfigureAwait(false)
                : null;
            var request = new WorkerRequest(session.TenantId, session.Id, app.Id, language, body.Channel)
            {
                Region = session.Region, MapVersionId = map.Id, PersonaId = persona.Id, MaxMinutes = persona.MaxMinutes,
                CredentialRef = app.CredentialRef, Visitor = visitor ?? new WorkerVisitor(null, null, null, null),
            };
            assignment = await AssignAsync(workers, request, loggers.CreateLogger(typeof(SessionCreateEndpoint)), ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Client gone or the orchestrator failed: close the session and give the link use back, without the request token.
            await FailAsync(db, session, caller, "assign_failed", CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        if (assignment is null)
        {
            await FailAsync(db, session, caller, "no_capacity", ct).ConfigureAwait(false);
            throw new ApiException(ErrorCodes.NoCapacity, 503, "No capacity", "No demo agent is free right now; retry shortly.")
            {
                RetryAfterSeconds = 5,
            };
        }

        await SetStatusAsync(db, session.Id, "assigned", assignment.WorkerId, null, ct).ConfigureAwait(false);
        return Results.Created($"/v1/sessions/{session.Id}", new CreateSessionResponse(session.Id, assignment.LiveKitUrl,
            assignment.VisitorToken, new SessionPersona(persona.Name, null, persona.Languages), persona.MaxMinutes));
    }

    /// <summary>
    /// Uses the link, upserts the visitor and inserts the session and its first event in one transaction, in FK order:
    /// the model maps the SQL schema without navigations, so EF does not order these inserts itself.
    /// </summary>
    private static async Task<Session> RecordRequestAsync(HttpContext http, DemoAgentDb db, Caller caller,
        CreateSessionRequest body, TargetApp app, ProductMap map, Persona persona, Tenant tenantRow, string language,
        IpHasher ipHasher, ConcurrencyLimits limits, CancellationToken ct)
    {
        Session? session = null;
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (tx.ConfigureAwait(false))
            {
                if (caller.LinkId is { } linkId)
                {
                    await UseLinkAsync(db, linkId, ct).ConfigureAwait(false);
                }

                var visitorId = await UpsertVisitorAsync(db, caller, body.Visitor, ct).ConfigureAwait(false);
                var clientIpHash = ipHasher.Hash(http.Connection.RemoteIpAddress);
                await CheckConcurrencyAsync(db, tenantRow, visitorId, clientIpHash, limits, ct).ConfigureAwait(false);
                session = new Session
                {
                    Id = Guid.CreateVersion7(), TenantId = caller.TenantId, AppId = app.Id, PersonaId = persona.Id,
                    MapVersionId = map.Id, VisitorId = visitorId, Channel = body.Channel, LinkTokenId = caller.LinkId,
                    Status = "requested", Language = language, Region = tenantRow.Region, ClientIpHash = clientIpHash,
                    UserAgent = UserAgent(http),
                };
                db.Sessions.Add(session);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                db.SessionEvents.Add(RequestedEvent(session, body));
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
            }
        }).ConfigureAwait(false);
        return session!;
    }

    private static async Task<Caller> FromWidgetAsync(HttpContext http, CreateSessionRequest body, WidgetKeyResolver keys,
        CancellationToken ct)
    {
        var key = http.Request.Headers[WidgetKeyHeader].ToString();
        var resolved = await keys.ResolveAsync(key, ct).ConfigureAwait(false)
            ?? throw new ApiException(ErrorCodes.Unauthorized, 401, "Unauthorized", "Unknown widget key.");
        var origin = http.Request.Headers.Origin.ToString();
        if (string.IsNullOrEmpty(origin)
            || !resolved.AllowedOrigins.Contains(origin.TrimEnd('/'), StringComparer.OrdinalIgnoreCase))
        {
            throw ApiException.Forbidden("This origin may not use the widget key.");
        }

        return new Caller(resolved.TenantId, body.AppId!.Value, null, null);
    }

    private static async Task<Caller> FromLinkAsync(CreateSessionRequest body, OpsDataSource ops, CancellationToken ct)
    {
        var command = ops.CreateCommand(
            "SELECT id, tenant_id, app_id, prefill, expires_at, uses, max_uses FROM core.link_tokens WHERE token_hash = @hash");
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue("hash", LinkEndpoints.HashToken(body.LinkToken!));
            var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    throw ApiException.NotFound("Link");
                }

                var appId = reader.GetGuid(2);
                if (body.AppId is { } requested && requested != appId)
                {
                    throw ApiException.NotFound("Link");
                }

                if (reader.GetFieldValue<DateTimeOffset>(4) <= DateTimeOffset.UtcNow || reader.GetInt32(5) >= reader.GetInt32(6))
                {
                    throw ApiException.Forbidden("This link has expired or was used up.");
                }

                return new Caller(reader.GetGuid(1), appId, reader.GetGuid(0), JsonDocument.Parse(reader.GetString(3)));
            }
        }
    }

    private static async Task UseLinkAsync(DemoAgentDb db, Guid linkId, CancellationToken ct)
    {
        var used = await db.LinkTokens.Where(l => l.Id == linkId && l.Uses < l.MaxUses && l.ExpiresAt > DateTimeOffset.UtcNow)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.Uses, l => l.Uses + 1), ct).ConfigureAwait(false);
        if (used == 0)
        {
            throw ApiException.Forbidden("This link has expired or was used up.");
        }
    }

    /// <summary>
    /// Inside the request transaction, serialized per tenant by an advisory lock, so parallel requests cannot all pass
    /// the count; the lock wait is bounded (503 when exceeded). A refusal rolls the transaction back (the link use
    /// too). A visitor without an email is counted by client address hash instead, so one anonymous caller cannot
    /// take all of the tenant's slots.
    /// </summary>
    private static async Task CheckConcurrencyAsync(DemoAgentDb db, Tenant tenant, Guid? visitorId, string? clientIpHash,
        ConcurrencyLimits limits, CancellationToken ct)
    {
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '3s'", ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({tenant.Id.ToString()}, 0))", ct)
            .ConfigureAwait(false);
        var since = limits.Now() - ConcurrencyLimits.OpenWindow;
        var open = db.Sessions.Where(s => ConcurrencyLimits.OpenStatuses.Contains(s.Status) && s.RequestedAt > since);
        if (await open.CountAsync(ct).ConfigureAwait(false) >= limits.ForPlan(tenant.Plan))
        {
            throw TooMany("The tenant's concurrent demo limit is reached.", 30);
        }

        var mine = visitorId is { } visitor ? open.Where(s => s.VisitorId == visitor)
            : clientIpHash is { } hash ? open.Where(s => s.VisitorId == null && s.ClientIpHash == hash)
            : null;
        if (mine is not null && await mine.CountAsync(ct).ConfigureAwait(false) >= limits.PerVisitor)
        {
            throw TooMany("This visitor already has the maximum number of demos open.", 60);
        }
    }

    /// <summary>
    /// Widget CAPTCHA (ADR 0028): the tenant's widget sessions from this address hash in the last hour (RLS scopes the
    /// count to the tenant). Without an address hash (no IP_HASH_KEY) there is nothing to count and the rule is skipped.
    /// Answered as 429 so the widget page can read it through the Gateway's CORS rules (only 2xx and 429 are readable).
    /// </summary>
    private static async Task CheckCaptchaAsync(HttpContext http, DemoAgentDb db, string? clientIpHash, CaptchaPolicy captcha,
        CancellationToken ct)
    {
        if (!captcha.Enabled || clientIpHash is null)
        {
            return;
        }

        var since = captcha.WindowStart();
        var recent = await db.Sessions.CountAsync(s => s.Channel == "widget" && s.ClientIpHash == clientIpHash && s.RequestedAt > since, ct)
            .ConfigureAwait(false);
        var token = http.Request.Headers[CaptchaPolicy.TokenHeader].ToString();
        if (!await captcha.PassesAsync(recent, token, ct).ConfigureAwait(false))
        {
            throw new ApiException(ErrorCodes.CaptchaRequired, StatusCodes.Status429TooManyRequests, "CAPTCHA required",
                "Several demos were started from this network in the last hour; complete the challenge to continue.")
            {
                // The widget renders this challenge and retries with X-Captcha-Token (ADR 0045). Site keys are public.
                Extensions = new Dictionary<string, object?>
                {
                    ["captcha"] = new Dictionary<string, string?> { ["provider"] = captcha.Provider, ["site_key"] = captcha.SiteKey },
                },
            };
        }
    }

    private static ApiException TooMany(string detail, int retryAfterSeconds) =>
        new(ErrorCodes.RateLimited, 429, "Too many requests", detail) { RetryAfterSeconds = retryAfterSeconds };

    private static async Task FailAsync(DemoAgentDb db, Session session, Caller caller, string reason, CancellationToken ct)
    {
        await SetStatusAsync(db, session.Id, "failed", null, reason, ct).ConfigureAwait(false);
        if (caller.LinkId is { } linkId)
        {
            await db.LinkTokens.Where(l => l.Id == linkId && l.Uses > 0)
                .ExecuteUpdateAsync(s => s.SetProperty(l => l.Uses, l => l.Uses - 1), ct).ConfigureAwait(false);
        }
    }

    private static async Task CheckQuotaAsync(DemoAgentDb db, Tenant tenant, CancellationToken ct)
    {
        if (!tenant.HardStopAtAllowance)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var month = new DateOnly(now.Year, now.Month, 1);
        var used = await db.UsageMonthly.Where(u => u.Month == month).Select(u => (decimal?)u.Minutes).FirstOrDefaultAsync(ct)
            .ConfigureAwait(false) ?? 0m;
        if (used >= tenant.MonthlyMinutesAllowance)
        {
            throw new ApiException(ErrorCodes.QuotaExceeded, 402, "Monthly minutes allowance reached",
                $"Tenant has used {used:0} of {tenant.MonthlyMinutesAllowance} minutes this month.");
        }
    }

    /// <summary>
    /// Finds or creates the visitor. Input is unverified, so an existing visitor's name and company are never changed
    /// here (only last_seen_at); on a link, the prefill the tenant wrote wins over what the caller sends. Insert is
    /// race-free through ON CONFLICT on (tenant_id, email).
    /// </summary>
    private static async Task<Guid?> UpsertVisitorAsync(DemoAgentDb db, Caller caller, SessionVisitor? input, CancellationToken ct)
    {
        var prefill = caller.Prefill?.RootElement;
        string? Prefilled(string field) =>
            prefill is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() : null;
        var email = (Prefilled("email") ?? input?.Email)?.Trim().ToLowerInvariant();
        var name = Prefilled("name") ?? input?.Name;
        var company = Prefilled("company") ?? input?.Company;
        var role = Prefilled("role");
        if (email is null && name is null && company is null)
        {
            return null;
        }

        var id = Guid.CreateVersion7();
        if (email is null)
        {
            db.Visitors.Add(new Visitor { Id = id, TenantId = caller.TenantId, Name = name, Company = company, Role = role });
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return id;
        }

        var ids = await db.Database.SqlQuery<Guid>($"""
            INSERT INTO core.visitors (id, tenant_id, email, name, company, role)
            VALUES ({id}, {caller.TenantId}, {email}, {name}, {company}, {role})
            ON CONFLICT (tenant_id, email) DO UPDATE SET last_seen_at = now()
            RETURNING id AS "Value"
            """).ToListAsync(ct).ConfigureAwait(false);
        return ids[0];
    }

    private static async Task<WorkerAssignment?> AssignAsync(IWorkerAssigner workers, WorkerRequest request, ILogger logger,
        CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(AssignTimeout);
        try
        {
            return await workers.AssignAsync(request, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            LogAssignTimeout(logger, request.SessionId);
            return null;
        }
    }

    private static Task<int> SetStatusAsync(DemoAgentDb db, Guid id, string status, string? workerId, string? endReason,
        CancellationToken ct) =>
        // Only a session still "requested" moves: a worker may already have taken it live.
        db.Sessions.Where(s => s.Id == id && s.Status == "requested").ExecuteUpdateAsync(s => s
            .SetProperty(x => x.Status, status)
            .SetProperty(x => x.WorkerId, workerId)
            .SetProperty(x => x.EndReason, endReason)
            .SetProperty(x => x.EndedAt, endReason == null ? null : DateTimeOffset.UtcNow), ct);

    private static SessionEvent RequestedEvent(Session session, CreateSessionRequest body) => new()
    {
        Id = Guid.CreateVersion7(), TenantId = session.TenantId, SessionId = session.Id, Ts = session.RequestedAt,
        Type = "session.requested", Actor = "system",
        Payload = JsonSerializer.SerializeToDocument(new { channel = session.Channel, page_url = body.PageUrl, utm = body.Utm }),
    };

    private static ApiException NotReady(string detail) => new(ErrorCodes.AppNotReady, 409, "App not ready", detail);

    private static string? UserAgent(HttpContext http)
    {
        var agent = http.Request.Headers.UserAgent.ToString();
        return agent.Length == 0 ? null : agent[..Math.Min(agent.Length, 300)];
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Worker assignment timed out for session {SessionId}")]
    private static partial void LogAssignTimeout(ILogger logger, Guid sessionId);
}
