using System.Security.Cryptography;
using System.Text.Json;
using DemoAgent.Meetings.Api;
using DemoAgent.Meetings.Data;
using DemoAgent.Shared.Http;
using DemoAgent.Shared.Secrets;
using DemoAgent.Shared.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DemoAgent.Meetings.EntryPoints.Calendar;

/// <summary>
/// Connecting, listing, configuring and removing calendar connections for the current tenant (task 2.5). The OAuth
/// <c>state</c> is a 10-minute Data Protection token bound to tenant, user and provider; the callback must come back
/// from the same signed-in user. Tokens go to the secret store only (ADR 0034).
/// </summary>
public sealed partial class CalendarConnectionService(
    MeetingsDb db, ITenantContext tenant, CalendarProviders providers, EntryPointProtector protector, ISecretStore secrets,
    MeetingBotService bots, IOptions<MeetingsOptions> options, TimeProvider clock, ILogger<CalendarConnectionService> logger)
{
    public static readonly TimeSpan StateLifetime = TimeSpan.FromMinutes(10);

    private Guid TenantId => tenant.TenantId
        ?? throw new MeetingsException(ErrorCodes.Unauthorized, 401, "Unauthorized", "No tenant on the request.");

    public CalendarAuthorizeResponse Authorize(string? providerName, Guid userId)
    {
        var provider = providers.Configured(providerName);
        var state = JsonSerializer.Serialize(new OAuthState(TenantId, userId, provider.Name,
            Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))));
        return new CalendarAuthorizeResponse(provider.AuthorizationUrl(protector.ProtectState(state, StateLifetime),
            options.Value.CalendarRedirectUri));
    }

    public async Task<CalendarConnectionView> ConnectAsync(CalendarConnectRequest request, Guid userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Code) || request.Code.Length > 4096 || string.IsNullOrWhiteSpace(request.State)
            || request.State.Length > 4096)
        {
            throw MeetingsException.Validation("code", "code and state are required.");
        }

        var payload = protector.UnprotectState(request.State);
        var state = payload is null ? null : JsonSerializer.Deserialize<OAuthState>(payload);
        if (state is null || state.TenantId != TenantId || state.UserId != userId)
        {
            throw MeetingsException.Validation("state", "The sign-in expired or belongs to someone else; connect again.");
        }

        if (!await new CoreRecords(db).UserExistsAsync(userId, ct).ConfigureAwait(false))
        {
            throw new MeetingsException(ErrorCodes.Forbidden, 403, "Forbidden", "Only users of this account can connect a calendar.");
        }

        var provider = providers.Configured(state.Provider);
        CalendarTokens tokens;
        try
        {
            tokens = await provider.ExchangeCodeAsync(request.Code, options.Value.CalendarRedirectUri, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is CalendarProviderException or HttpRequestException or TaskCanceledException
                                   && !ct.IsCancellationRequested)
        {
            LogExchangeFailed(provider.Name, (ex as CalendarProviderException)?.Code ?? ex.GetType().Name);
            throw MeetingsException.Validation("code", "The calendar provider did not accept the sign-in; connect again.");
        }

        var connection = await db.CalendarConnections
            .FirstOrDefaultAsync(c => c.UserId == userId && c.Provider == provider.Name, ct).ConfigureAwait(false);
        if (connection is null)
        {
            connection = CalendarConnection.Create(TenantId, userId, provider.Name, clock.GetUtcNow());
            db.CalendarConnections.Add(connection);
        }
        else
        {
            connection.Reconnected();
        }

        await secrets.SetAsync(connection.TokenRef, tokens.ToSecret(), ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        LogConnected(connection.Id, provider.Name);
        return CalendarConnectionView.From(connection, userId);
    }

    public async Task<IReadOnlyList<CalendarConnectionView>> ListAsync(Guid? userId, CancellationToken ct)
    {
        var list = await db.CalendarConnections.AsNoTracking().OrderBy(c => c.CreatedAt).ToListAsync(ct).ConfigureAwait(false);
        return [.. list.Select(c => CalendarConnectionView.From(c, userId))];
    }

    public async Task<CalendarConnectionView> UpdateAsync(Guid id, CalendarUpdateRequest request, Guid? userId, bool isAdmin,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var connection = await OwnAsync(id, userId, isAdmin, ct).ConfigureAwait(false);
        var rule = request.AutoJoinRule ?? connection.AutoJoinRule;
        if (!AutoJoinRules.All.Contains(rule))
        {
            throw MeetingsException.Validation("auto_join_rule", "auto_join_rule must be invited_agent_address, external_attendees or manual.");
        }

        if (request.AppId is { } appId && !await new CoreRecords(db).AppExistsAsync(appId, ct).ConfigureAwait(false))
        {
            throw MeetingsException.NotFound("Target app");
        }

        connection.Configure(rule, request.AppId);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return CalendarConnectionView.From(connection, userId);
    }

    /// <summary>Removes the connection, wipes its tokens and cancels the bots it scheduled that have not joined yet.</summary>
    public async Task DeleteAsync(Guid id, Guid? userId, bool isAdmin, CancellationToken ct)
    {
        var connection = await OwnAsync(id, userId, isAdmin, ct).ConfigureAwait(false);
        var botIds = await db.CalendarEvents.AsNoTracking().Where(e => e.ConnectionId == id && e.MeetingBotId != null)
            .Select(e => e.MeetingBotId!.Value).ToListAsync(ct).ConfigureAwait(false);
        foreach (var botId in botIds)
        {
            var bot = await bots.GetAsync(botId, ct).ConfigureAwait(false);
            if (bot.Status == "scheduled")
            {
                await bots.LeaveAsync(botId, ct).ConfigureAwait(false);
            }
        }

        // ISecretStore has no delete: the entry is overwritten with an empty value (ADR 0034).
        await secrets.SetAsync(connection.TokenRef, new Dictionary<string, string>(), ct).ConfigureAwait(false);
        db.CalendarConnections.Remove(connection);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        LogRemoved(id);
    }

    /// <summary>A connection the caller may change: their own, or any for admins.</summary>
    public async Task<CalendarConnection> OwnAsync(Guid id, Guid? userId, bool isAdmin, CancellationToken ct)
    {
        var connection = await db.CalendarConnections.FirstOrDefaultAsync(c => c.Id == id, ct).ConfigureAwait(false)
            ?? throw MeetingsException.NotFound("Calendar connection");
        return isAdmin || connection.UserId == userId
            ? connection
            : throw new MeetingsException(ErrorCodes.Forbidden, 403, "Forbidden", "Only the owner or an admin may change this connection.");
    }

    private sealed record OAuthState(Guid TenantId, Guid UserId, string Provider, string Nonce);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Calendar code exchange with {Provider} failed: {Code}")]
    private partial void LogExchangeFailed(string provider, string code);

    [LoggerMessage(Level = LogLevel.Information, Message = "Calendar connection {ConnectionId} ({Provider}) connected")]
    private partial void LogConnected(Guid connectionId, string provider);

    [LoggerMessage(Level = LogLevel.Information, Message = "Calendar connection {ConnectionId} removed")]
    private partial void LogRemoved(Guid connectionId);
}
