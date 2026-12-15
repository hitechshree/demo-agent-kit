using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Auth;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Metering;
using DemoAgent.Shared.Tenancy;
using DemoAgent.Shared.Metering;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Endpoints;

internal sealed record UsageCurrentResponse(
    string Month, string Plan, decimal MinutesUsed, int Allowance, int Pct, string AlertLevel, bool HardStop, bool Blocked,
    int Sessions, decimal CostUsd,
    [property: JsonPropertyName("alert_80_sent_at")] DateTimeOffset? Alert80SentAt,
    [property: JsonPropertyName("alert_100_sent_at")] DateTimeOffset? Alert100SentAt);

internal sealed record UsageSettingsRequest(bool? HardStop);

/// <summary>
/// Usage of the current month (03-api.md 4.5, console banner), the monthly billing export and the hard-stop setting
/// (ADR 0027). The tenant comes from the token only (hard rule 7).
/// </summary>
internal static class UsageEndpoints
{
    public const string MonthFormat = "yyyy-MM";

    private static readonly string[] ExportHeader =
    [
        "month", "session_id", "app_id", "app_name", "channel", "status", "end_reason", "started_at", "ended_at", "duration_s",
        "billed_minutes", "cost_usd",
    ];

    public static RouteGroupBuilder MapUsage(this RouteGroupBuilder v1)
    {
        var group = v1.MapGroup("/usage").WithTags("Usage");
        group.MapGet("/current", CurrentAsync).RequireAuthorization(Roles.Viewer);
        group.MapGet("/export", ExportAsync).RequireAuthorization(Roles.Admin);
        group.MapPut("/settings", SettingsAsync).RequireAuthorization(Roles.Owner);
        return group;
    }

    private static async Task<IResult> CurrentAsync(DemoAgentDb db, ITenantContext tenant, UsageQuota quota, CancellationToken ct) =>
        Results.Ok(ToResponse(await StatusAsync(db, tenant, quota, ct).ConfigureAwait(false)));

    private static async Task<UsageStatus> StatusAsync(DemoAgentDb db, ITenantContext tenant, UsageQuota quota, CancellationToken ct)
    {
        var tenantId = tenant.Require();
        var row = await db.Tenants.AsNoTracking().SingleOrDefaultAsync(t => t.Id == tenantId, ct).ConfigureAwait(false)
            ?? throw ApiException.NotFound("Tenant");
        return await quota.StatusAsync(db, row, ct).ConfigureAwait(false);
    }

    private static UsageCurrentResponse ToResponse(UsageStatus s) =>
        new(s.Month.ToString(MonthFormat, CultureInfo.InvariantCulture), s.Plan, s.MinutesUsed, s.Allowance, s.Percent,
            UsageMath.Wire(s.Level), s.HardStop, s.Blocked, s.Sessions, s.CostUsd, s.Alert80SentAt, s.Alert100SentAt);

    /// <summary>Owner only: switches the hard stop (402 on new sessions once the allowance is used up). Audit-logged.</summary>
    private static async Task<IResult> SettingsAsync(UsageSettingsRequest body, HttpContext http, DemoAgentDb db, ITenantContext tenant,
        UsageQuota quota, CancellationToken ct)
    {
        if (body?.HardStop is not { } hardStop)
        {
            throw ApiException.Validation("hard_stop", "hard_stop (true or false) is required.");
        }

        var tenantId = tenant.Require();
        var before = await db.Tenants.AsNoTracking().Where(t => t.Id == tenantId).Select(t => t.HardStopAtAllowance)
            .SingleAsync(ct).ConfigureAwait(false);
        await db.Tenants.Where(t => t.Id == tenantId)
            .ExecuteUpdateAsync(t => t.SetProperty(x => x.HardStopAtAllowance, hardStop), ct).ConfigureAwait(false);
        await http.AuditAsync(db, tenantId, "usage.hard_stop_changed", "tenant", tenantId, new { hard_stop = before },
            new { hard_stop = hardStop }, ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return Results.Ok(ToResponse(await StatusAsync(db, tenant, quota, ct).ConfigureAwait(false)));
    }

    /// <summary>
    /// Admin+: the metered sessions of one UTC month as CSV, one row per session. No visitor data (names, emails, IPs)
    /// is exported; every cell goes through <see cref="Csv.Escape"/> (formula-injection guard).
    /// </summary>
    private static IResult ExportAsync(string? month, DemoAgentDb db, ITenantContext tenant)
    {
        tenant.Require();
        if (month is null || month.Length != MonthFormat.Length
            || !DateOnly.TryParseExact(month + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start))
        {
            throw ApiException.Validation("month", "month must look like YYYY-MM.");
        }

        var from = new DateTimeOffset(start.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var to = from.AddMonths(1);
        var rows = db.Sessions.AsNoTracking()
            .Where(s => s.MeteredAt != null && s.EndedAt >= from && s.EndedAt < to)
            .OrderBy(s => s.EndedAt).ThenBy(s => s.Id)
            .Select(s => new ExportRow(s.Id, s.AppId, db.TargetApps.Where(a => a.Id == s.AppId).Select(a => a.Name).FirstOrDefault(),
                s.Channel, s.Status, s.EndReason, s.StartedAt, s.EndedAt, s.DurationS, s.CostUsd))
            .AsAsyncEnumerable();
        return Results.Stream(stream => WriteCsvAsync(stream, month, rows), "text/csv; charset=utf-8", $"usage-{month}.csv");
    }

    private sealed record ExportRow(
        Guid SessionId, Guid AppId, string? AppName, string Channel, string Status, string? EndReason, DateTimeOffset? StartedAt,
        DateTimeOffset? EndedAt, int? DurationS, decimal? CostUsd);

    private static async Task WriteCsvAsync(Stream stream, string month, IAsyncEnumerable<ExportRow> rows)
    {
        var writer = new StreamWriter(stream, new UTF8Encoding(false));
        await using (writer.ConfigureAwait(false))
        {
            await writer.WriteAsync(Csv.Line(ExportHeader)).ConfigureAwait(false);
            await foreach (var r in rows.ConfigureAwait(false))
            {
                await writer.WriteAsync(Csv.Line(ExportCells(month, r))).ConfigureAwait(false);
            }
        }
    }

    private static string?[] ExportCells(string month, ExportRow r) =>
    [
        month, r.SessionId.ToString("D"), r.AppId.ToString("D"), r.AppName, r.Channel, r.Status, r.EndReason, Iso(r.StartedAt),
        Iso(r.EndedAt), r.DurationS?.ToString(CultureInfo.InvariantCulture),
        UsageMath.BilledMinutes(r.DurationS).ToString(CultureInfo.InvariantCulture),
        (r.CostUsd ?? 0m).ToString("0.0000", CultureInfo.InvariantCulture),
    ];

    private static string? Iso(DateTimeOffset? at) => at?.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
}
