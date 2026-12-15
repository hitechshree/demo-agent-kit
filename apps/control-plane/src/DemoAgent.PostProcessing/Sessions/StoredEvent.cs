using System.Text.Json;

namespace DemoAgent.PostProcessing.Sessions;

/// <summary>One row of <c>core.session_events</c> (01-contracts.md section 4).</summary>
public sealed record StoredEvent(DateTimeOffset Ts, string? TurnId, string Type, string Actor, JsonElement Payload)
{
    public string? Text(string key) =>
        Payload.ValueKind == JsonValueKind.Object && Payload.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    public int? Number(string key) =>
        Payload.ValueKind == JsonValueKind.Object && Payload.TryGetProperty(key, out var value)
            && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : null;
}
