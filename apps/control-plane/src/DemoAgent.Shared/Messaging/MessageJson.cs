using System.Text.Json;

namespace DemoAgent.Shared.Messaging;

/// <summary>JSON for queue messages: the generated contracts carry their own snake_case names and enum converters.</summary>
public static class MessageJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.General);

    public static byte[] Serialize<T>(T message) => JsonSerializer.SerializeToUtf8Bytes(message, Options);

    public static T? Deserialize<T>(ReadOnlySpan<byte> body) => JsonSerializer.Deserialize<T>(body, Options);
}
