using DemoAgent.Shared.Http;

namespace DemoAgent.Meetings.Api;

/// <summary>An error with a code from 03-api.md section 3, written as RFC 9457 problem details.</summary>
public sealed class MeetingsException : Exception
{
    public MeetingsException(string code, int status, string title, string? detail = null,
        IReadOnlyDictionary<string, string[]>? errors = null)
        : base(title)
    {
        Code = code;
        Status = status;
        Detail = detail;
        Errors = errors;
    }

    public MeetingsException()
        : this(ErrorCodes.Internal, StatusCodes.Status500InternalServerError, "Internal error")
    {
    }

    public MeetingsException(string message)
        : this(ErrorCodes.Internal, StatusCodes.Status500InternalServerError, message)
    {
    }

    public MeetingsException(string message, Exception innerException)
        : base(message, innerException)
    {
        Code = ErrorCodes.Internal;
        Status = StatusCodes.Status500InternalServerError;
    }

    public string Code { get; }

    public int Status { get; }

    public string? Detail { get; }

    public IReadOnlyDictionary<string, string[]>? Errors { get; }

    public static MeetingsException NotFound(string entity) =>
        new(ErrorCodes.NotFound, StatusCodes.Status404NotFound, "Not found", $"{entity} was not found.");

    public static MeetingsException Conflict(string detail) =>
        new(ErrorCodes.Conflict, StatusCodes.Status409Conflict, "Conflict", detail);

    public static MeetingsException Validation(IReadOnlyDictionary<string, string[]> errors) =>
        new(ErrorCodes.ValidationFailed, StatusCodes.Status400BadRequest, "Validation failed", null, errors);

    public static MeetingsException Validation(string field, string message) =>
        Validation(new Dictionary<string, string[]> { [field] = [message] });
}
