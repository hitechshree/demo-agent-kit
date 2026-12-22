using System.Text.RegularExpressions;
using DemoAgent.Meetings.Api;
using DemoAgent.Meetings.Data;
using DemoAgent.Meetings.EntryPoints.Calendar;
using DemoAgent.Meetings.EntryPoints.Slack;
using DemoAgent.Shared.Http;
using DemoAgent.Shared.Tenancy;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace DemoAgent.Meetings.EntryPoints.Settings;

/// <summary>The tenant's entry-point settings: agent invite address and the linked Slack workspace (ADR 0034).</summary>
public sealed partial class EntrySettingsService(MeetingsDb db, ITenantContext tenant, AgentAddress agentAddress,
    CalendarProviders providers, IServiceProvider services, TimeProvider clock)
{
    private Guid TenantId => tenant.TenantId
        ?? throw new MeetingsException(ErrorCodes.Unauthorized, 401, "Unauthorized", "No tenant on the request.");

    public async Task<EntrySettingsView> GetAsync(CancellationToken ct)
    {
        var settings = await db.EntrySettings.AsNoTracking().FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var fallback = await agentAddress.DefaultAsync(TenantId, ct).ConfigureAwait(false);
        return new EntrySettingsView(settings?.AgentAddress ?? fallback, settings?.AgentAddress, fallback, settings?.SlackTeamId,
            settings?.SlackDefaultAppId, settings?.SlackTimezone ?? EntrySettings.DefaultTimezone,
            services.GetService<SlackSignature>() is not null, providers.Availability);
    }

    public async Task<EntrySettingsView> UpdateAsync(EntrySettingsRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var address = Blank(request.AgentAddress)?.ToLowerInvariant();
        var team = Blank(request.SlackTeamId)?.ToUpperInvariant();
        var zone = Blank(request.SlackTimezone) ?? EntrySettings.DefaultTimezone;
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (address is not null && (address.Length > 320 || !EmailPattern().IsMatch(address)))
        {
            errors["agent_address"] = ["agent_address must be an email address."];
        }

        if (team is not null && !TeamPattern().IsMatch(team))
        {
            errors["slack_team_id"] = ["slack_team_id must be a Slack workspace id such as T0123ABCD."];
        }

        if (zone.Length > 64 || !SlackSchedule.IsKnownZone(zone))
        {
            errors["slack_timezone"] = ["slack_timezone must be an IANA time zone such as Asia/Kolkata."];
        }

        if (errors.Count > 0)
        {
            throw MeetingsException.Validation(errors);
        }

        if (request.SlackDefaultAppId is { } appId && !await new CoreRecords(db).AppExistsAsync(appId, ct).ConfigureAwait(false))
        {
            throw MeetingsException.NotFound("Target app");
        }

        var settings = await db.EntrySettings.FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (settings is null)
        {
            settings = EntrySettings.Create(TenantId);
            db.EntrySettings.Add(settings);
        }

        settings.Update(address, team, request.SlackDefaultAppId, zone, clock.GetUtcNow());
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            throw MeetingsException.Conflict("This Slack workspace is already linked to another account.");
        }

        return await GetAsync(ct).ConfigureAwait(false);
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    [GeneratedRegex("^[^\\s@]+@[^\\s@]+\\.[^\\s@]+\\z", RegexOptions.CultureInvariant)]
    private static partial Regex EmailPattern();

    [GeneratedRegex("^[TE][A-Z0-9]{2,30}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex TeamPattern();
}
