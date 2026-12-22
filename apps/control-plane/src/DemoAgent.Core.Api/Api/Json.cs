using System.Text.Json;

namespace DemoAgent.Core.Api.Api;

/// <summary>Conversions between request <see cref="JsonElement"/>s and stored <see cref="JsonDocument"/>s.</summary>
internal static class Json
{
    public static JsonDocument Doc(JsonElement element) => JsonDocument.Parse(element.GetRawText());

    public static JsonDocument? DocOrNull(JsonElement? element) =>
        element is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } value ? Doc(value) : null;

    public static JsonElement El(JsonDocument document) => document.RootElement.Clone();

    public static JsonElement? ElOrNull(JsonDocument? document) => document?.RootElement.Clone();

    public static bool IsObject(JsonElement element) => element.ValueKind == JsonValueKind.Object;

    public static bool IsArray(JsonElement element) => element.ValueKind == JsonValueKind.Array;
}
