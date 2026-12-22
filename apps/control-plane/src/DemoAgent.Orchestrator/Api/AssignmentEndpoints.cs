using System.Security.Cryptography;
using System.Text;
using DemoAgent.Orchestrator.Assignment;
using DemoAgent.Shared.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;

namespace DemoAgent.Orchestrator.Api;

/// <summary>
/// Internal API for Core.Api: <c>POST /internal/v1/assignments</c>. Not routed by the Gateway and not published
/// outside the cluster network; every <c>/internal</c> request must carry <c>Authorization: Bearer
/// ORCHESTRATOR_API_TOKEN</c>, checked before the body is read (ADR 0014). 200 with the assignment, 204 when no worker
/// became ready before the timeout, 400 for an invalid request (checked before a worker is taken).
/// </summary>
public static class AssignmentEndpoints
{
    public const string Path = "/internal/v1/assignments";
    public const string TestJobPath = "/internal/v1/test-jobs";

    /// <summary>64 KiB: a test job carries a playbook and the app's forbidden rules (ADR 0041).</summary>
    public const long MaxBodyBytes = 64 * 1024;

    public static WebApplication MapAssignmentEndpoints(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapPost(Path, AssignAsync);
        app.MapPost(TestJobPath, TestJobAsync);
        return app;
    }

    /// <summary>Rejects unauthenticated <c>/internal</c> requests before routing and model binding, and caps the body.</summary>
    public static WebApplication UseInternalAuth(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.UseWhen(ctx => ctx.Request.Path.StartsWithSegments("/internal", StringComparison.OrdinalIgnoreCase), branch =>
            branch.Use(async (http, next) =>
            {
                var expected = http.RequestServices.GetRequiredService<IOptions<OrchestratorOptions>>().Value.ApiToken;
                if (string.IsNullOrEmpty(expected) || !Matches(BearerToken(http.Request), expected))
                {
                    await Results.Problem(type: ErrorCodes.TypeBase + ErrorCodes.Unauthorized, title: "Unauthorized",
                        statusCode: StatusCodes.Status401Unauthorized).ExecuteAsync(http).ConfigureAwait(false);
                    return;
                }

                if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
                {
                    size.MaxRequestBodySize = MaxBodyBytes;
                }

                await next(http).ConfigureAwait(false);
            }));
        return app;
    }

    private static async Task<IResult> AssignAsync(AssignRequest? request, AssignmentService assignments,
        IOptions<OrchestratorOptions> options, CancellationToken ct)
    {
        if (AssignRequestRules.Problem(request, options.Value.Region) is { } problem)
        {
            return Results.Problem(type: ErrorCodes.TypeBase + ErrorCodes.ValidationFailed, title: "Validation failed",
                detail: problem, statusCode: StatusCodes.Status400BadRequest);
        }

        var result = await assignments.AssignAsync(request!, ct).ConfigureAwait(false);
        return result is null ? Results.NoContent() : Results.Ok(result);
    }

    /// <summary>202 with the worker id when a ready worker took the test job, 204 when none did (ADR 0041).</summary>
    private static async Task<IResult> TestJobAsync(TestJobRequest? request, TestJobService jobs, IOptions<OrchestratorOptions> options,
        CancellationToken ct)
    {
        if (TestJobService.Problem(request, options.Value.Region) is { } problem)
        {
            return Results.Problem(type: ErrorCodes.TypeBase + ErrorCodes.ValidationFailed, title: "Validation failed",
                detail: problem, statusCode: StatusCodes.Status400BadRequest);
        }

        var worker = await jobs.DispatchAsync(request!, ct).ConfigureAwait(false);
        return worker is null ? Results.NoContent() : Results.Accepted(value: new { WorkerId = worker });
    }

    private static string BearerToken(HttpRequest request)
    {
        const string scheme = "Bearer ";
        var header = request.Headers.Authorization.ToString();
        return header.StartsWith(scheme, StringComparison.Ordinal) ? header[scheme.Length..] : string.Empty;
    }

    /// <summary>Constant-time comparison of fixed-length digests, so timing reveals neither content nor length.</summary>
    public static bool Matches(string given, string expected) =>
        CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(given)),
            SHA256.HashData(Encoding.UTF8.GetBytes(expected)));
}
