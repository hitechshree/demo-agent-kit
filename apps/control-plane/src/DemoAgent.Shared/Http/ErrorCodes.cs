namespace DemoAgent.Shared.Http;

/// <summary>Error codes of 03-api.md section 3; the problem type is <see cref="TypeBase"/> + code.</summary>
public static class ErrorCodes
{
    public const string TypeBase = "https://errors.demoagent.dev/";
    public const string ValidationFailed = "validation_failed";
    public const string Unauthorized = "unauthorized";
    public const string Forbidden = "forbidden";
    public const string NotFound = "not_found";
    public const string Conflict = "conflict";
    public const string QuotaExceeded = "quota_exceeded";
    public const string NoCapacity = "no_capacity";
    public const string RateLimited = "rate_limited";
    public const string AppNotReady = "app_not_ready";
    public const string CaptchaRequired = "captcha_required";
    public const string StorageUnavailable = "storage_unavailable";
    public const string Internal = "internal";

    /// <summary>Default code for a bare status code (for example 401 from the authentication middleware).</summary>
    public static string ForStatus(int status) => status switch
    {
        400 => ValidationFailed,
        401 => Unauthorized,
        403 => Forbidden,
        404 => NotFound,
        409 => Conflict,
        402 => QuotaExceeded,
        429 => RateLimited,
        503 => NoCapacity,
        _ => Internal,
    };
}
