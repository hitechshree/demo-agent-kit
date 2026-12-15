using System.Text.Json;
using DemoAgent.Meetings.Transport;
using DemoAgent.Shared.Http;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace DemoAgent.Meetings.Api;

/// <summary>
/// Exceptions -> problem details. Unexpected errors become <c>internal</c> without detail and only their type is
/// logged: messages could carry request data such as a meeting URL (hard rule 12).
/// </summary>
internal sealed partial class MeetingsExceptionHandler(IProblemDetailsService problems, ILogger<MeetingsExceptionHandler> logger)
    : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        var (code, status, title, detail, errors) = exception switch
        {
            MeetingsException e => (e.Code, e.Status, e.Message, e.Detail, e.Errors),
            BadHttpRequestException or JsonException => (ErrorCodes.ValidationFailed, 400, "Validation failed",
                "The request body or parameters could not be read.", null),
            MeetingTransportException => (ErrorCodes.NoCapacity, 503, "Meeting provider unavailable",
                "The meeting provider did not accept the request; retry shortly.", null),
            OperationCanceledException when httpContext.RequestAborted.IsCancellationRequested =>
                ("client_closed", StatusCodes.Status499ClientClosedRequest, "Client closed request", null, null),
            _ => (ErrorCodes.Internal, 500, "Internal error", null, (IReadOnlyDictionary<string, string[]>?)null),
        };
        httpContext.Response.StatusCode = status;
        if (status == StatusCodes.Status499ClientClosedRequest)
        {
            return true;
        }

        if (status >= 500)
        {
            LogError(exception.GetType().Name, httpContext.Request.Path.Value ?? "");
        }

        return await problems.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            Exception = exception,
            ProblemDetails = new ProblemDetails
            {
                Type = ErrorCodes.TypeBase + code,
                Status = status,
                Title = title,
                Detail = detail,
                Extensions = { ["errors"] = errors },
            },
        }).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "{Error} on {Path}")]
    private partial void LogError(string error, string path);
}
