using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace DemoAgent.Shared.Http;

/// <summary>
/// RFC 9457 bodies of 03-api.md section 3 for every service: <c>type</c> = errors.demoagent.dev/&lt;code&gt;, <c>title</c>,
/// <c>status</c>, <c>instance</c>, <c>trace_id</c> and <c>errors</c>, also for bare status codes such as a 401 from
/// the authentication middleware.
/// </summary>
public static class ProblemShape
{
    public static IServiceCollection AddDemoAgentProblemShape(this IServiceCollection services) =>
        services.AddProblemDetails(o => o.CustomizeProblemDetails = ctx =>
        {
            var problem = ctx.ProblemDetails;
            var status = problem.Status ?? ctx.HttpContext.Response.StatusCode;
            if (problem.Type is null || !problem.Type.StartsWith(ErrorCodes.TypeBase, StringComparison.Ordinal))
            {
                problem.Type = ErrorCodes.TypeBase + ErrorCodes.ForStatus(status);
            }

            problem.Instance ??= ctx.HttpContext.Request.Path;
            problem.Extensions["trace_id"] = Activity.Current?.TraceId.ToString() ?? ctx.HttpContext.TraceIdentifier;
            problem.Extensions.TryAdd("errors", null);
            problem.Extensions.Remove("traceId");
        });
}
