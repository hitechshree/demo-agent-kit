using System.Text.Json;
using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Auth;
using DemoAgent.Core.Api.Data;
using DemoAgent.Shared.Tenancy;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Endpoints;

internal sealed record DeleteVisitorRequest(string Email);

internal sealed record DeleteVisitorResponse(int Visitors, int Sessions);

internal sealed record VisitorExport(
    IReadOnlyList<object> Visitors, IReadOnlyList<object> Sessions, IReadOnlyList<object> Briefs, IReadOnlyList<object> Events);

internal sealed class DeleteVisitorRequestValidator : AbstractValidator<DeleteVisitorRequest>
{
    public DeleteVisitorRequestValidator() => RuleFor(r => r.Email).NotEmpty().EmailAddress().MaximumLength(320);
}

/// <summary>
/// Visitor data rights (03-api.md 4.6). Delete (admin+) removes the visitor, their briefs and session events at once
/// and keeps the sessions without a visitor (usage stays countable). Export is owner only. Visitor emails are stored
/// lower-case (SessionCreateEndpoint), so matching is exact on the lower-cased input.
/// </summary>
internal static class PrivacyEndpoints
{
    public const int MaxExportEvents = 10_000;

    public static RouteGroupBuilder MapPrivacy(this RouteGroupBuilder v1)
    {
        var group = v1.MapGroup("/privacy").WithTags("Privacy");
        group.MapPost("/delete-visitor", DeleteAsync).RequireAuthorization(Roles.Admin)
            .AddEndpointFilter<ValidationFilter<DeleteVisitorRequest>>();
        group.MapGet("/export-visitor", ExportAsync).RequireAuthorization(Roles.Owner);
        // Same export with the email in the body, so it stays out of proxy and access logs (ADR 0012).
        group.MapPost("/export-visitor", (DeleteVisitorRequest body, HttpContext http, DemoAgentDb db, ITenantContext tenant,
            CancellationToken ct) => ExportAsync(body.Email, http, db, tenant, ct)).RequireAuthorization(Roles.Owner);
        return group;
    }

    private static async Task<IResult> DeleteAsync(DeleteVisitorRequest body, HttpContext http, DemoAgentDb db,
        ITenantContext tenant, CancellationToken ct)
    {
        var tenantId = tenant.Require();
        var email = body.Email.Trim().ToLowerInvariant();
        var result = new DeleteVisitorResponse(0, 0);
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (tx.ConfigureAwait(false))
            {
                var visitors = await db.Visitors.Where(v => v.Email == email)
                    .Select(v => v.Id).ToListAsync(ct).ConfigureAwait(false);
                var sessions = await db.Sessions.Where(s => s.VisitorId != null && visitors.Contains(s.VisitorId.Value))
                    .Select(s => s.Id).ToListAsync(ct).ConfigureAwait(false);
                // Webhook payloads (brief.ready carries the brief) go with the briefs (ADR 0026).
                await db.IntegrationDeliveries.Where(d => d.SessionId != null && sessions.Contains(d.SessionId.Value))
                    .ExecuteDeleteAsync(ct).ConfigureAwait(false);
                await db.Briefs.Where(b => sessions.Contains(b.SessionId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
                await db.SessionEvents.Where(e => sessions.Contains(e.SessionId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
                await db.Sessions.Where(s => sessions.Contains(s.Id))
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.VisitorId, (Guid?)null), ct).ConfigureAwait(false);
                await db.Visitors.Where(v => visitors.Contains(v.Id)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
                // Share links prefilled with this visitor keep working, without their identity.
                await db.Database.ExecuteSqlAsync(
                    $"UPDATE core.link_tokens SET prefill = '{{}}'::jsonb WHERE lower(prefill->>'email') = {email}", ct)
                    .ConfigureAwait(false);
                await db.Sessions.Where(s => sessions.Contains(s.Id))
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.UserAgent, (string?)null).SetProperty(x => x.ClientIpHash, (string?)null), ct)
                    .ConfigureAwait(false);
                result = new DeleteVisitorResponse(visitors.Count, sessions.Count);
                await http.AuditAsync(db, tenantId, "privacy.delete_visitor", "visitor", null, null, result, ct).ConfigureAwait(false);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
            }
        }).ConfigureAwait(false);
        return Results.Accepted(value: result);
    }

    private static async Task<IResult> ExportAsync(string? email, HttpContext http, DemoAgentDb db, ITenantContext tenant,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(email) || email.Length > 320 || !System.Net.Mail.MailAddress.TryCreate(email.Trim(), out var parsed)
            || !string.Equals(parsed.Address, email.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw ApiException.Validation("email", "A valid email is required.");
        }

        var normalized = email.Trim().ToLowerInvariant();
        var visitors = await db.Visitors.AsNoTracking().Where(v => v.Email == normalized)
            .ToListAsync(ct).ConfigureAwait(false);
        var visitorIds = visitors.Select(v => v.Id).ToList();
        var sessions = await db.Sessions.AsNoTracking().Where(s => s.VisitorId != null && visitorIds.Contains(s.VisitorId.Value))
            .ToListAsync(ct).ConfigureAwait(false);
        var sessionIds = sessions.Select(s => s.Id).ToList();
        var briefs = await db.Briefs.AsNoTracking().Where(b => sessionIds.Contains(b.SessionId)).ToListAsync(ct).ConfigureAwait(false);
        var events = await db.SessionEvents.AsNoTracking().Where(e => sessionIds.Contains(e.SessionId)).OrderBy(e => e.Ts)
            .Take(MaxExportEvents).ToListAsync(ct).ConfigureAwait(false);
        await http.AuditAsync(db, tenant.Require(), "privacy.export_visitor", "visitor", null, null,
            new { visitors = visitors.Count, sessions = sessions.Count }, ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return Results.Ok(new VisitorExport(
            visitors.Select(v => (object)new { v.Id, v.Email, v.Name, v.Company, v.Role, v.Phone, Enrichment = Json.El(v.Enrichment), v.FirstSeenAt, v.LastSeenAt }).ToList(),
            sessions.Select(s => (object)new { s.Id, s.AppId, s.Channel, s.Status, s.Language, s.RequestedAt, s.StartedAt, s.EndedAt, s.EndReason, s.DurationS }).ToList(),
            briefs.Select(b => (object)new { b.Id, b.SessionId, Body = Json.El(b.Body), b.LeadScore, b.CreatedAt }).ToList(),
            events.Select(e => (object)new { e.Id, e.SessionId, e.Ts, e.Type, e.Actor, Payload = Json.El(e.Payload) }).ToList()));
    }
}
