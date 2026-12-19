using DemoAgent.Meetings.EntryPoints.Widget;
using DemoAgent.Shared.Auth;
using DemoAgent.Shared.Http;
using Microsoft.AspNetCore.Authorization;
using DemoAgent.Shared.Contracts;

namespace DemoAgent.Meetings.Api;

/// <summary>
/// 03-api.md section 4.4: POST/GET /v1/meetings/bots, leave, pause, resume. Admin JWT; the tenant comes from the
/// token (hard rule 7). Sending, stopping and steering a bot needs editor or higher; reading needs viewer.
/// </summary>
public static class MeetingEndpoints
{
    public const string ViewerPolicy = "meetings-viewer";
    public const string EditorPolicy = "meetings-editor";
    public const int DefaultListLimit = 100;

    public static RouteGroupBuilder MapMeetingBots(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var bots = app.MapGroup("/v1/meetings/bots").WithTags("Meetings");
        // Anonymous at the routing level: a signed-in editor (admin console, API) or a widget key (ADR 0034).
        bots.MapPost("/", CreateAsync).AllowAnonymous();
        bots.MapGet("/", (int? limit, MeetingBotService service, CancellationToken ct) =>
            service.ListAsync(limit ?? DefaultListLimit, ct)).RequireAuthorization(ViewerPolicy);
        bots.MapGet("/{id:guid}", (Guid id, MeetingBotService service, CancellationToken ct) => service.GetAsync(id, ct))
            .RequireAuthorization(ViewerPolicy);
        bots.MapPost("/{id:guid}/leave", (Guid id, MeetingBotService service, CancellationToken ct) => service.LeaveAsync(id, ct))
            .RequireAuthorization(EditorPolicy);
        bots.MapPost("/{id:guid}/pause", (Guid id, MeetingBotService service, CancellationToken ct) =>
            CommandAsync(service, id, MeetingCommandCommand.Pause, ct)).RequireAuthorization(EditorPolicy);
        bots.MapPost("/{id:guid}/resume", (Guid id, MeetingBotService service, CancellationToken ct) =>
            CommandAsync(service, id, MeetingCommandCommand.Resume, ct)).RequireAuthorization(EditorPolicy);
        return bots;
    }

    private static async Task<IResult> CreateAsync(HttpContext http, IAuthorizationService authorization, CancellationToken ct)
    {
        var signedIn = http.User.Identity?.IsAuthenticated == true || http.Request.Headers.Authorization.Count > 0;
        if (!signedIn && http.Request.Headers.ContainsKey(WidgetMeetingJoin.WidgetKeyHeader))
        {
            return await http.RequestServices.GetRequiredService<WidgetMeetingJoin>().HandleAsync(http, ct).ConfigureAwait(false);
        }

        if (http.User.Identity?.IsAuthenticated != true)
        {
            return Results.Problem(type: ErrorCodes.TypeBase + ErrorCodes.Unauthorized, title: "Unauthorized", statusCode: 401);
        }

        if (!(await authorization.AuthorizeAsync(http.User, EditorPolicy).ConfigureAwait(false)).Succeeded)
        {
            return Results.Problem(type: ErrorCodes.TypeBase + ErrorCodes.Forbidden, title: "Forbidden", statusCode: 403);
        }

        var body = await http.Request.ReadFromJsonAsync<CreateBotRequest>(ct).ConfigureAwait(false)
            ?? throw MeetingsException.Validation("body", "A JSON body is required.");
        var service = http.RequestServices.GetRequiredService<MeetingBotService>();
        var requester = Guid.TryParse(http.User.FindFirst(JwtSetup.SubjectClaim)?.Value, out var sub) ? sub : (Guid?)null;
        var created = await service.CreateAsync(body, requester, ct).ConfigureAwait(false);
        return Results.Created($"/v1/meetings/bots/{created.MeetingBotId}", created);
    }

    private static async Task<IResult> CommandAsync(MeetingBotService service, Guid id, MeetingCommandCommand command,
        CancellationToken ct) =>
        Results.Accepted($"/v1/meetings/bots/{id}", await service.CommandAsync(id, command, ct).ConfigureAwait(false));
}
