using System.Text.Json;
using DemoAgent.Meetings.Domain;

namespace DemoAgent.Meetings.Api;

/// <summary>Validation of <see cref="CreateBotRequest"/>; returns the platform when valid.</summary>
public static class CreateBotRules
{
    public const int MaxBuyerContextBytes = 4096;
    public static readonly TimeSpan MaxScheduleAhead = TimeSpan.FromDays(30);
    public static readonly TimeSpan PastTolerance = TimeSpan.FromMinutes(5);

    public static string Validate(CreateBotRequest request, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(request);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var platform = MeetingPlatforms.Detect(request.MeetingUrl);
        if (platform is null)
        {
            errors["meeting_url"] = ["meeting_url must be an https Zoom, Microsoft Teams or Google Meet link."];
        }

        if (request.AppId is null || request.AppId == Guid.Empty)
        {
            errors["app_id"] = ["app_id is required."];
        }

        if (request.PersonaId == Guid.Empty)
        {
            errors["persona_id"] = ["persona_id must be a valid id."];
        }

        if (request.JoinAt is { } joinAt && (joinAt < now - PastTolerance || joinAt > now + MaxScheduleAhead))
        {
            errors["join_at"] = ["join_at must be between now and 30 days ahead."];
        }

        if (request.BuyerContext is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } context
            && (context.ValueKind != JsonValueKind.Object || context.GetRawText().Length > MaxBuyerContextBytes))
        {
            errors["buyer_context"] = [$"buyer_context must be an object of at most {MaxBuyerContextBytes} bytes."];
        }

        return errors.Count > 0 ? throw MeetingsException.Validation(errors) : platform!;
    }
}
