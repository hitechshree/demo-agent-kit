using DemoAgent.Shared.Auth;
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

    public static RouteGroupBuilder MapMeetingBots(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var bots = app.MapGroup("/v1/meetings/bots").WithTags("Meetings");
        bots.MapPost("/", CreateAsync).RequireAuthorization(EditorPolicy);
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

    private static async Task<IResult> CreateAsync(CreateBotRequest body, HttpContext http, MeetingBotService service,
        CancellationToken ct)
    {
        var requester = Guid.TryParse(http.User.FindFirst(JwtSetup.SubjectClaim)?.Value, out var sub) ? sub : (Guid?)null;
        var created = await service.CreateAsync(body, requester, ct).ConfigureAwait(false);
        return Results.Created($"/v1/meetings/bots/{created.MeetingBotId}", created);
    }

    private static async Task<IResult> CommandAsync(MeetingBotService service, Guid id, MeetingCommandCommand command,
        CancellationToken ct) =>
        Results.Accepted($"/v1/meetings/bots/{id}", await service.CommandAsync(id, command, ct).ConfigureAwait(false));
}
