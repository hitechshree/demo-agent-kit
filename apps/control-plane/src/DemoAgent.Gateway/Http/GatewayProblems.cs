using Microsoft.AspNetCore.Mvc;

namespace DemoAgent.Gateway.Http;

/// <summary>RFC 9457 problems written by the Gateway itself, with the codes of 03-api.md section 3.</summary>
public static class GatewayProblems
{
    public static async Task WriteAsync(HttpContext http, int status, string code, string title, string? detail = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        http.Response.StatusCode = status;
        await http.RequestServices.GetRequiredService<IProblemDetailsService>().WriteAsync(new ProblemDetailsContext
        {
            HttpContext = http,
            ProblemDetails = new ProblemDetails
            {
                Type = DemoAgent.Shared.Http.ErrorCodes.TypeBase + code, Status = status, Title = title, Detail = detail, Instance = http.Request.Path,
            },
        }).ConfigureAwait(false);
    }
}
