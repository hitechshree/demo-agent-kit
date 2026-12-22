using DemoAgent.Shared.Hosting;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Auth;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Shared.Tenancy;
using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Endpoints;

internal sealed record LinkPrefill(string? Name, string? Email, string? Company, string? Role, string? ReasonContacted);

internal sealed record LinkRequest(Guid AppId, LinkPrefill? Prefill, int? ExpiresInDays, int? MaxUses);

/// <summary>The link token appears only here, once; the database keeps its SHA-256.</summary>
internal sealed record LinkResponse(Guid Id, Uri Url, bool TokenShownOnce, DateTimeOffset ExpiresAt, int MaxUses);

/// <summary>A link as listed (GET /v1/links); the token itself is never readable again.</summary>
internal sealed record LinkSummary(
    Guid Id, Guid AppId, JsonElement Prefill, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, int MaxUses, int Uses);

internal sealed class LinkPrefillValidator : AbstractValidator<LinkPrefill>
{
    public LinkPrefillValidator()
    {
        RuleLevelCascadeMode = CascadeMode.Stop;
        RuleFor(p => p.Name).MaximumLength(120);
        RuleFor(p => p.Email).EmailAddress().MaximumLength(320);
        RuleFor(p => p.Company).MaximumLength(200);
        RuleFor(p => p.Role).MaximumLength(120);
        RuleFor(p => p.ReasonContacted).MaximumLength(500);
    }
}

internal sealed class LinkRequestValidator : AbstractValidator<LinkRequest>
{
    public LinkRequestValidator()
    {
        RuleLevelCascadeMode = CascadeMode.Stop;
        RuleFor(r => r.AppId).NotEmpty();
        RuleFor(r => r.Prefill!).SetValidator(new LinkPrefillValidator()).When(r => r.Prefill is not null);
        RuleFor(r => r.ExpiresInDays).InclusiveBetween(1, 90);
        RuleFor(r => r.MaxUses).InclusiveBetween(1, 100);
    }
}

/// <summary>Share links (03-api.md 4.3): POST /v1/links and CSV bulk creation. Editor+.</summary>
internal static class LinkEndpoints
{
    public const int MaxBulkRows = 1000;

    public static RouteGroupBuilder MapLinks(this RouteGroupBuilder v1)
    {
        var group = v1.MapGroup("/links").WithTags("Links").RequireAuthorization(Roles.Editor);
        group.MapGet("", ListAsync);
        group.MapPost("", CreateAsync).AddEndpointFilter<ValidationFilter<LinkRequest>>();
        group.MapPost("/bulk", BulkAsync).DisableAntiforgery();
        return group;
    }

    /// <summary>SHA-256 (hex) of a link token: the only form stored.</summary>
    public static string HashToken(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public const int MaxListed = 500;

    /// <summary>Newest links first (at most <see cref="MaxListed"/>), optionally for one app.</summary>
    private static async Task<IResult> ListAsync([FromQuery(Name = "app_id")] Guid? appId, DemoAgentDb db, CancellationToken ct)
    {
        var query = db.LinkTokens.AsNoTracking();
        query = appId is null ? query : query.Where(l => l.AppId == appId);
        var rows = await query.OrderByDescending(l => l.CreatedAt).ThenByDescending(l => l.Id).Take(MaxListed)
            .ToListAsync(ct).ConfigureAwait(false);
        return Results.Ok(rows.Select(l => new LinkSummary(l.Id, l.AppId, l.Prefill.RootElement.Clone(), l.CreatedAt,
            l.ExpiresAt, l.MaxUses, l.Uses)).ToList());
    }

    private static async Task<IResult> CreateAsync(LinkRequest body, HttpContext http, DemoAgentDb db,
        ITenantContext tenant, IConfiguration config, CancellationToken ct)
    {
        var context = await LinkContextAsync(http, db, tenant, body.AppId, ct).ConfigureAwait(false);
        var link = NewLink(context, body.Prefill, body.ExpiresInDays ?? 14, body.MaxUses ?? 5, config);
        db.LinkTokens.Add(link.Entity);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return Results.Created($"/v1/links/{link.Entity.Id}",
            new LinkResponse(link.Entity.Id, link.Url, true, link.Entity.ExpiresAt, link.Entity.MaxUses));
    }

    private static async Task<IResult> BulkAsync(IFormFile? file, [FromForm(Name = "app_id")] Guid appId,
        [FromForm(Name = "expires_in_days")] int? expiresInDays, [FromForm(Name = "max_uses")] int? maxUses,
        HttpContext http, DemoAgentDb db, ITenantContext tenant, IConfiguration config, CancellationToken ct)
    {
        if (file is null || file.Length == 0)
        {
            throw ApiException.Validation("file", "A CSV file is required.");
        }

        if (expiresInDays is < 1 or > 90)
        {
            throw ApiException.Validation("expires_in_days", "expires_in_days must be 1-90.");
        }

        if (maxUses is < 1 or > 100)
        {
            throw ApiException.Validation("max_uses", "max_uses must be 1-100.");
        }

        List<string[]> rows;
        using (var reader = new StreamReader(file.OpenReadStream(), Encoding.UTF8))
        {
            rows = Csv.Parse(await reader.ReadToEndAsync(ct).ConfigureAwait(false));
        }

        var context = await LinkContextAsync(http, db, tenant, appId, ct).ConfigureAwait(false);
        var prefills = BulkPrefills(rows);
        var output = new StringBuilder("name,email,company,role,reason_contacted,url,expires_at\r\n");
        foreach (var prefill in prefills)
        {
            var link = NewLink(context, prefill, expiresInDays ?? 14, maxUses ?? 5, config);
            db.LinkTokens.Add(link.Entity);
            output.Append(Csv.Line([prefill.Name, prefill.Email, prefill.Company, prefill.Role, prefill.ReasonContacted,
                link.Url.ToString(), link.Entity.ExpiresAt.ToString("O", CultureInfo.InvariantCulture)]));
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return Results.File(Encoding.UTF8.GetBytes(output.ToString()), "text/csv", "links.csv");
    }

    private static List<LinkPrefill> BulkPrefills(List<string[]> rows)
    {
        if (rows.Count < 2)
        {
            throw ApiException.Validation("file", "The CSV needs a header row and at least one data row.");
        }

        if (rows.Count - 1 > MaxBulkRows)
        {
            throw ApiException.Validation("file", $"At most {MaxBulkRows} rows per upload.");
        }

        var header = rows[0].Select(h => h.Trim().ToLowerInvariant()).ToArray();
        string? Cell(string[] row, string column)
        {
            var index = Array.IndexOf(header, column);
            return index >= 0 && index < row.Length && row[index].Trim().Length > 0 ? row[index].Trim() : null;
        }

        var validator = new LinkPrefillValidator();
        var prefills = new List<LinkPrefill>();
        for (var i = 1; i < rows.Count; i++)
        {
            var prefill = new LinkPrefill(Cell(rows[i], "name"), Cell(rows[i], "email"), Cell(rows[i], "company"),
                Cell(rows[i], "role"), Cell(rows[i], "reason_contacted"));
            var result = validator.Validate(prefill);
            if (!result.IsValid)
            {
                throw ApiException.Validation($"file.row[{i}]", result.Errors[0].ErrorMessage);
            }

            prefills.Add(prefill);
        }

        return prefills;
    }

    private sealed record LinkContext(Guid TenantId, string TenantSlug, Guid AppId, Guid? UserId);

    private sealed record NewLinkResult(LinkToken Entity, Uri Url);

    private static async Task<LinkContext> LinkContextAsync(HttpContext http, DemoAgentDb db, ITenantContext tenant,
        Guid appId, CancellationToken ct)
    {
        var tenantId = tenant.Require();
        await AppEndpoints.FindAppAsync(db, appId, ct).ConfigureAwait(false);
        var slug = await db.Tenants.Where(t => t.Id == tenantId).Select(t => t.Slug).SingleAsync(ct).ConfigureAwait(false);
        return new LinkContext(tenantId, slug, appId, await http.CurrentUserIdAsync(db, ct).ConfigureAwait(false));
    }

    private static NewLinkResult NewLink(LinkContext context, LinkPrefill? prefill, int days, int maxUses, IConfiguration config)
    {
        var token = Base64Url(RandomNumberGenerator.GetBytes(32));
        var entity = new LinkToken
        {
            Id = Guid.CreateVersion7(), TenantId = context.TenantId, AppId = context.AppId, TokenHash = HashToken(token),
            Prefill = JsonSerializer.SerializeToDocument(prefill ?? new LinkPrefill(null, null, null, null, null), PrefillJson),
            CreatedBy = context.UserId, ExpiresAt = DateTimeOffset.UtcNow.AddDays(days), MaxUses = maxUses,
        };
        var baseUrl = (config["PUBLIC_BASE_URL"] is { Length: > 0 } b ? b
            : DeploymentEnvironment.IsDevelopmentLike(config) ? "http://localhost:8080"
            : throw new InvalidOperationException("PUBLIC_BASE_URL must be set outside local, dev and test.")).TrimEnd('/');
        return new NewLinkResult(entity, new Uri($"{baseUrl}/d/{context.TenantSlug}/{token}"));
    }

    private static readonly JsonSerializerOptions PrefillJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
