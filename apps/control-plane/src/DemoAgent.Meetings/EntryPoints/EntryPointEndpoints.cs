using DemoAgent.Meetings.Api;
using DemoAgent.Meetings.EntryPoints.Calendar;
using DemoAgent.Meetings.EntryPoints.Settings;
using DemoAgent.Shared.Auth;
using DemoAgent.Shared.Http;

namespace DemoAgent.Meetings.EntryPoints;

/// <summary>
/// Admin API of the entry points (ADR 0034): settings (viewer reads, admin writes), calendar connections (a user
/// connects their own calendar as editor+; owners of a connection or admins change or remove it).
/// </summary>
public static class EntryPointEndpoints
{
    public const string AdminPolicy = "meetings-admin";

    public static RouteGroupBuilder MapEntryPoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var group = app.MapGroup("/v1/meetings").WithTags("Meetings");
        group.MapGet("/settings", (EntrySettingsService s, CancellationToken ct) => s.GetAsync(ct))
            .RequireAuthorization(MeetingEndpoints.ViewerPolicy);
        group.MapPut("/settings", (EntrySettingsRequest body, EntrySettingsService s, CancellationToken ct) => s.UpdateAsync(body, ct))
            .RequireAuthorization(AdminPolicy);

        var calendar = group.MapGroup("/calendar");
        calendar.MapPost("/authorize", (CalendarAuthorizeRequest body, HttpContext http, CalendarConnectionService s) =>
            s.Authorize(body.Provider, UserId(http))).RequireAuthorization(MeetingEndpoints.EditorPolicy);
        calendar.MapGet("/connections", (HttpContext http, CalendarConnectionService s, CancellationToken ct) =>
            s.ListAsync(OptionalUserId(http), ct)).RequireAuthorization(MeetingEndpoints.ViewerPolicy);
        calendar.MapPost("/connections", async (CalendarConnectRequest body, HttpContext http, CalendarConnectionService s,
            CancellationToken ct) =>
        {
            var view = await s.ConnectAsync(body, UserId(http), ct).ConfigureAwait(false);
            return Results.Created($"/v1/meetings/calendar/connections/{view.Id}", view);
        }).RequireAuthorization(MeetingEndpoints.EditorPolicy);
        calendar.MapPatch("/connections/{id:guid}", (Guid id, CalendarUpdateRequest body, HttpContext http, CalendarConnectionService s,
            CancellationToken ct) => s.UpdateAsync(id, body, OptionalUserId(http), IsAdmin(http), ct))
            .RequireAuthorization(MeetingEndpoints.EditorPolicy);
        calendar.MapDelete("/connections/{id:guid}", async (Guid id, HttpContext http, CalendarConnectionService s, CancellationToken ct) =>
        {
            await s.DeleteAsync(id, OptionalUserId(http), IsAdmin(http), ct).ConfigureAwait(false);
            return Results.NoContent();
        }).RequireAuthorization(MeetingEndpoints.EditorPolicy);
        calendar.MapPost("/connections/{id:guid}/sync", async (Guid id, HttpContext http, CalendarConnectionService s,
            CalendarSync sync, CancellationToken ct) =>
        {
            await s.OwnAsync(id, OptionalUserId(http), IsAdmin(http), ct).ConfigureAwait(false);
            return await sync.SyncAsync(id, ct).ConfigureAwait(false);
        }).RequireAuthorization(MeetingEndpoints.EditorPolicy);
        return group;
    }

    private static Guid? OptionalUserId(HttpContext http) =>
        Guid.TryParse(http.User.FindFirst(JwtSetup.SubjectClaim)?.Value, out var id) ? id : null;

    private static Guid UserId(HttpContext http) => OptionalUserId(http)
        ?? throw new MeetingsException(ErrorCodes.Forbidden, 403, "Forbidden", "Only signed-in users can connect a calendar.");

    private static bool IsAdmin(HttpContext http) => http.User.IsInRole("admin") || http.User.IsInRole("owner");
}
