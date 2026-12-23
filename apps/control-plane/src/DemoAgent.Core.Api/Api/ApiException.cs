using DemoAgent.Shared.Http;

namespace DemoAgent.Core.Api.Api;

/// <summary>An error with a code from 03-api.md section 3, turned into RFC 9457 problem details by the handler.</summary>
public sealed class ApiException : Exception
{
    public ApiException(string code, int status, string title, string? detail = null,
        IReadOnlyDictionary<string, string[]>? errors = null)
        : base(title)
    {
        Code = code;
        Status = status;
        Detail = detail;
        Errors = errors;
    }

    public ApiException()
        : this(ErrorCodes.Internal, StatusCodes.Status500InternalServerError, "Internal error")
    {
    }

    public ApiException(string message)
        : this(ErrorCodes.Internal, StatusCodes.Status500InternalServerError, message)
    {
    }

    public ApiException(string message, Exception innerException)
        : base(message, innerException)
    {
        Code = ErrorCodes.Internal;
        Status = StatusCodes.Status500InternalServerError;
    }

    public string Code { get; }

    public int Status { get; }

    public string? Detail { get; }

    public IReadOnlyDictionary<string, string[]>? Errors { get; }

    /// <summary>Seconds for a <c>Retry-After</c> header (set by the handler: the exception middleware clears headers).</summary>
    public int? RetryAfterSeconds { get; init; }

    /// <summary>Extra problem members (RFC 9457 extensions), e.g. the CAPTCHA challenge for <c>captcha_required</c>.</summary>
    public IReadOnlyDictionary<string, object?>? Extensions { get; init; }

    public static ApiException NotFound(string entity) =>
        new(ErrorCodes.NotFound, StatusCodes.Status404NotFound, "Not found", $"{entity} was not found.");

    public static ApiException Conflict(string detail) =>
        new(ErrorCodes.Conflict, StatusCodes.Status409Conflict, "Conflict", detail);

    public static ApiException Validation(string field, string message) =>
        new(ErrorCodes.ValidationFailed, StatusCodes.Status400BadRequest, "Validation failed", null,
            new Dictionary<string, string[]> { [field] = [message] });

    public static ApiException Forbidden(string detail) =>
        new(ErrorCodes.Forbidden, StatusCodes.Status403Forbidden, "Forbidden", detail);
}
