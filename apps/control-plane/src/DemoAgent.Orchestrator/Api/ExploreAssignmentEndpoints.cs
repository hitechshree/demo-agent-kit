using DemoAgent.Orchestrator.Explore;
using DemoAgent.Shared.Http;
using Microsoft.Extensions.Options;

namespace DemoAgent.Orchestrator.Api;

/// <summary>
/// <c>POST /internal/v1/explore-assignments</c> (ADR 0043), behind the same bearer check as the session assignment API:
/// 200 with the worker id, 204 when no explore worker became ready in time, 400 for an invalid request.
/// </summary>
public static class ExploreAssignmentEndpoints
{
    public const string Path = "/internal/v1/explore-assignments";

    public static WebApplication MapExploreAssignmentEndpoints(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapPost(Path, AssignAsync);
        return app;
    }

    private static async Task<IResult> AssignAsync(ExploreAssignRequest? request, ExploreAssignmentService assignments,
        IOptions<OrchestratorOptions> options, CancellationToken ct)
    {
        if (ExploreAssignRequest.Problem(request, options.Value.Region) is { } problem)
        {
            return Results.Problem(type: ErrorCodes.TypeBase + ErrorCodes.ValidationFailed, title: "Validation failed",
                detail: problem, statusCode: StatusCodes.Status400BadRequest);
        }

        var result = await assignments.AssignAsync(request!, ct).ConfigureAwait(false);
        return result is null ? Results.NoContent() : Results.Ok(result);
    }
}
