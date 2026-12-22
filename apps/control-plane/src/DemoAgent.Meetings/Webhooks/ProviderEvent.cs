using System.Text.Json;
using System.Text.RegularExpressions;
using DemoAgent.Shared.Contracts;

namespace DemoAgent.Meetings.Webhooks;

/// <summary>A provider bot status event mapped to our state (03-api.md section 4.4).</summary>
public sealed partial record ProviderEvent(string EventType, string ProviderBotId, MeetingBotState? State, string? Detail)
{
    /// <summary>Provider event name -> bot state; anything else is logged and ignored.</summary>
    public static MeetingBotState? Map(string eventType) => eventType switch
    {
        "bot.joining_call" => MeetingBotState.Joining,
        "bot.in_waiting_room" => MeetingBotState.Waiting_room,
        "bot.in_call_recording" or "bot.in_call_not_recording" => MeetingBotState.In_call,
        "bot.call_ended" or "bot.done" => MeetingBotState.Left,
        "bot.fatal" => MeetingBotState.Failed,
        _ => null,
    };

    /// <summary>
    /// Reads <c>{"event": "...", "data": {"bot": {"id": "..."}, "data": {"sub_code": "..."}}}</c>. Null when the body
    /// is not such an object. The detail keeps only a short machine code (no free text that could carry a URL).
    /// </summary>
    public static ProviderEvent? Parse(ReadOnlySpan<byte> body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body.ToArray());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("event", out var type) || type.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty("bot", out var bot) || bot.ValueKind != JsonValueKind.Object
                || !bot.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String
                || id.GetString() is not { Length: > 0 and <= 200 } botId)
            {
                return null;
            }

            var eventType = type.GetString()!;
            return new ProviderEvent(eventType, botId, Map(eventType), ReadDetail(data));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ReadDetail(JsonElement data) =>
        data.TryGetProperty("data", out var inner) && inner.ValueKind == JsonValueKind.Object
        && inner.TryGetProperty("sub_code", out var sub) && sub.ValueKind == JsonValueKind.String
        && sub.GetString() is { } code && SafeCode().IsMatch(code)
            ? code
            : null;

    [GeneratedRegex("^[a-z0-9_.-]{1,64}$")]
    private static partial Regex SafeCode();
}
