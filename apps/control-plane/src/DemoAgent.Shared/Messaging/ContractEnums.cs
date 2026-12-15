using System.Reflection;
using System.Text.Json.Serialization;

namespace DemoAgent.Shared.Messaging;

/// <summary>The wire name of a generated contract enum value (for example <c>EndReason.Worker_error</c> -> "worker_error").</summary>
public static class ContractEnums
{
    public static string Wire<T>(T value)
        where T : struct, Enum
    {
        var name = value.ToString();
        return typeof(T).GetField(name)?.GetCustomAttribute<JsonStringEnumMemberNameAttribute>()?.Name ?? name.ToLowerInvariant();
    }
}
