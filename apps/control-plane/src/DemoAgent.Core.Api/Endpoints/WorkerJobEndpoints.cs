using System.Text.Json;
using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Auth;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Core.Api.Jobs;
using DemoAgent.Shared.Http;
using DemoAgent.Shared.Tenancy;

namespace DemoAgent.Core.Api.Endpoints;

/// <summary>A worker's result of a test job (ADR 0041). Text is bounded; it is shown to tenant admins as is.</summary>
internal sealed record TestJobResultRequest(bool Ok, string Message, int? FailedStep, int? StepsDone);

/// <summary>
/// <c>POST /internal/v1/worker/jobs/result</c>: the worker holding a test-job token reports the outcome. The job and
/// tenant come only from the validated token (hard rule 7); a late, repeated or unknown report changes nothing (204 either
/// way, so the answer reveals nothing). Not routed by the Gateway.
/// </summary>
internal static class WorkerJobEndpoints
{
    public const string ResultPath = "/internal/v1/worker/jobs/result";
    public const int MaxMessageChars = 500;

    public static void MapWorkerJobEndpoints(this IEndpointRouteBuilder app) =>
        app.MapPost(ResultPath, ReportAsync).RequireAuthorization(WorkerAuth.JobPolicy).ExcludeFromDescription();

    private static async Task<IResult> ReportAsync(TestJobResultRequest body, HttpContext http, TenantContext tenant,
        JobProgressRecorder recorder, CancellationToken ct)
    {
        (Guid jobId, Guid tenantId) = WorkerAuth.JobClaims(http.User)
            ?? throw new ApiException(ErrorCodes.Unauthorized, 401, "Unauthorized", "The worker token names no job.");
        tenant.Set(tenantId);
        var message = (body.Message ?? string.Empty)[..Math.Min(MaxMessageChars, body.Message?.Length ?? 0)];
        var result = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["ok"] = body.Ok, ["message"] = message,
            ["failed_step"] = body.FailedStep is { } f ? Math.Clamp(f, 0, 1000) : null,
            ["steps_done"] = body.StepsDone is { } d ? Math.Clamp(d, 0, 1000) : null,
        });
        var update = new JobUpdate(body.Ok ? JobStatuses.Succeeded : JobStatuses.Failed, null, result, body.Ok ? null : message, null);
        await recorder.RecordAsync(jobId, update, ct).ConfigureAwait(false);
        return Results.NoContent();
    }
}
