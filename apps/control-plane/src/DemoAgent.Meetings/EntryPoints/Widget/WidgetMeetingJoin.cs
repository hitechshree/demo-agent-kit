using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DemoAgent.Meetings.Api;
using DemoAgent.Meetings.Data;
using DemoAgent.Meetings.Domain;
using DemoAgent.Shared.Http;
using DemoAgent.Shared.Tenancy;

namespace DemoAgent.Meetings.EntryPoints.Widget;

/// <summary>
/// The widget's "Join my meeting instead" (task 2.5): anonymous, authorised by the publishable widget key and the
/// page's Origin (checked against the tenant's allowed origins, as Core.Api does for sessions), the URL must be a
/// Zoom/Teams/Meet link, and each visitor gets one join per 24 h. The bot joins through the scheduler (deferred) and
/// demos the key's app with the tenant's first persona; no recording.
/// </summary>
public sealed partial class WidgetMeetingJoin(OpsStore ops, TenantContext tenant, MeetingBotService bots, IVisitorDailyQuota quota,
    ILogger<WidgetMeetingJoin> logger)
{
    public const string WidgetKeyHeader = "X-Widget-Key";
    public const int MaxBodyBytes = 8 * 1024;

    public async Task<IResult> HandleAsync(HttpContext http, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(http);
        var key = http.Request.Headers[WidgetKeyHeader].ToString();
        if (key.Length is 0 or > 80 || await ops.ResolveWidgetKeyAsync(key, ct).ConfigureAwait(false) is not { } owner)
        {
            throw new MeetingsException(ErrorCodes.Unauthorized, 401, "Unauthorized", "Unknown widget key.");
        }

        var origin = http.Request.Headers.Origin.ToString();
        if (!owner.Origins.Contains(origin, StringComparer.OrdinalIgnoreCase))
        {
            throw new MeetingsException(ErrorCodes.Forbidden, 403, "Forbidden", "This page may not use the widget key.");
        }

        tenant.Set(owner.TenantId);
        var body = await ReadAsync(http, ct).ConfigureAwait(false);
        Validate(body);
        var quotaKey = QuotaKey(owner.TenantId, body.VisitorId!);
        if (await quota.TryTakeAsync(quotaKey, ct).ConfigureAwait(false) is { } wait)
        {
            LogQuota();
            // Returned, not thrown: the exception handler clears response headers, and Retry-After must survive.
            http.Response.Headers.RetryAfter = ((int)Math.Ceiling(wait.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
            return Results.Problem(type: ErrorCodes.TypeBase + ErrorCodes.RateLimited, title: "Too many requests",
                detail: "The assistant can join one of your meetings per day.", statusCode: 429);
        }

        try
        {
            var created = await bots.CreateAsync(new CreateBotRequest(body.MeetingUrl, body.AppId, null, null, null, false),
                new BotOrigin(null, BotSources.Widget, DeferJoin: true), ct).ConfigureAwait(false);
            LogCreated(created.MeetingBotId);
            return Results.Created((string?)null, created);
        }
        catch
        {
            await quota.ReleaseAsync(quotaKey, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    public static void Validate(WidgetJoinRequest body)
    {
        ArgumentNullException.ThrowIfNull(body);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (MeetingPlatforms.Detect(body.MeetingUrl) is null)
        {
            errors["meeting_url"] = ["Please paste a Zoom, Microsoft Teams or Google Meet link."];
        }

        if (body.AppId is null || body.AppId == Guid.Empty)
        {
            errors["app_id"] = ["app_id is required."];
        }

        if (body.VisitorId is null || !VisitorPattern().IsMatch(body.VisitorId))
        {
            errors["visitor_id"] = ["visitor_id is required."];
        }

        if (errors.Count > 0)
        {
            throw MeetingsException.Validation(errors);
        }
    }

    /// <summary>A hash, so the quota store never holds the visitor id itself.</summary>
    public static string QuotaKey(Guid tenantId, string visitorId) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{tenantId:N}:{visitorId}")));

    private static async Task<WidgetJoinRequest> ReadAsync(HttpContext http, CancellationToken ct)
    {
        var bytes = await BodyReader.ReadAsync(http.Request, MaxBodyBytes, ct).ConfigureAwait(false)
            ?? throw MeetingsException.Validation("body", "Request body too large.");
        return JsonSerializer.Deserialize<WidgetJoinRequest>(bytes, SerializerOptions)
            ?? throw MeetingsException.Validation("body", "A JSON body is required.");
    }

    private static readonly JsonSerializerOptions SerializerOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    [GeneratedRegex("^[A-Za-z0-9-]{8,64}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex VisitorPattern();

    [LoggerMessage(Level = LogLevel.Information, Message = "Widget meeting join created meeting bot {MeetingBotId}")]
    private partial void LogCreated(Guid meetingBotId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Widget meeting join refused: visitor already used today's join")]
    private partial void LogQuota();
}
