using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace DemoAgent.Core.Api.Api;

/// <summary>
/// RFC 9457 everywhere (03-api.md section 3): every error body has <c>type</c> = errors.demoagent.dev/&lt;code&gt;,
/// <c>title</c>, <c>status</c>, <c>instance</c>, <c>trace_id</c> and <c>errors</c>. Unexpected exceptions become
/// <c>internal</c> without any detail; only their type is logged (messages can carry data, hard rule 12).
/// </summary>
public static partial class ProblemSetup
{
    public static IServiceCollection AddDemoAgentProblems(this IServiceCollection services)
    {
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
        services.AddExceptionHandler<ApiExceptionHandler>();
        return services;
    }

    public static WebApplication UseDemoAgentProblems(this WebApplication app)
    {
        app.UseExceptionHandler();
        app.UseStatusCodePages();
        return app;
    }

    /// <summary>A problem result for <paramref name="code"/>.</summary>
    public static IResult Problem(string code, int status, string title, string? detail = null,
        IReadOnlyDictionary<string, string[]>? errors = null) =>
        Results.Problem(new ProblemDetails
        {
            Type = ErrorCodes.TypeBase + code,
            Status = status,
            Title = title,
            Detail = detail,
            Extensions = { ["errors"] = errors },
        });

    private sealed partial class ApiExceptionHandler(IProblemDetailsService problems, ILogger<ApiExceptionHandler> logger)
        : IExceptionHandler
    {
        public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
        {
            var (code, status, title, detail, errors) = exception switch
            {
                ApiException api => (api.Code, api.Status, api.Message, api.Detail, api.Errors),
                BadHttpRequestException or JsonException => (ErrorCodes.ValidationFailed, 400, "Validation failed",
                    "The request body or parameters could not be read.", null),
                Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException => (ErrorCodes.Conflict, 409, "Conflict",
                    "The entity changed or was deleted meanwhile; reload and retry.", null),
                OperationCanceledException when httpContext.RequestAborted.IsCancellationRequested =>
                    ("client_closed", StatusCodes.Status499ClientClosedRequest, "Client closed request", null, null),
                _ when Postgres(exception) is { SqlState: "23505" } => (ErrorCodes.Conflict, 409, "Conflict",
                    "An entity with the same key already exists.", null),
                _ when Postgres(exception) is { SqlState: "23503" } => (ErrorCodes.Conflict, 409, "Conflict",
                    "A referenced entity does not exist, or the entity is still referenced.", null),
                _ when Postgres(exception) is { SqlState: "23514" or "22001" or "22P02" } => (ErrorCodes.ValidationFailed, 400,
                    "Validation failed", "A value is outside what the field allows.", null),
                _ => (ErrorCodes.Internal, 500, "Internal error", null, (IReadOnlyDictionary<string, string[]>?)null),
            };
            var path = httpContext.Request.Path.Value ?? string.Empty;
            if (status == StatusCodes.Status499ClientClosedRequest)
            {
                httpContext.Response.StatusCode = status;
                return true;
            }

            if (status == 500)
            {
                LogUnhandled(exception.GetType().Name, path);
            }
            else if (Postgres(exception) is { } pg)
            {
                LogConstraint(pg.SqlState, pg.ConstraintName ?? string.Empty, path);
            }

            httpContext.Response.StatusCode = status;
            if (exception is ApiException { RetryAfterSeconds: { } retry })
            {
                httpContext.Response.Headers.RetryAfter = retry.ToString(System.Globalization.CultureInfo.InvariantCulture);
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

        private static Npgsql.PostgresException? Postgres(Exception exception) =>
            exception as Npgsql.PostgresException ?? exception.InnerException as Npgsql.PostgresException;

        [LoggerMessage(Level = LogLevel.Error, Message = "Unhandled {Error} on {Path}")]
        private partial void LogUnhandled(string error, string path);

        [LoggerMessage(Level = LogLevel.Information, Message = "Constraint {SqlState} {Constraint} on {Path}")]
        private partial void LogConstraint(string sqlState, string constraint, string path);
    }
}
