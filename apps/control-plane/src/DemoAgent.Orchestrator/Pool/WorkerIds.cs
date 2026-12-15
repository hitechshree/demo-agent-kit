using System.Text.RegularExpressions;

namespace DemoAgent.Orchestrator.Pool;

/// <summary>
/// Worker ids come from Redis, which workers write; they end up in a queue name, a LiveKit identity and the worker
/// JWT, so only short lowercase ids are accepted (ADR 0014; the worker draws a fresh id per process).
/// </summary>
public static partial class WorkerIds
{
    public static bool IsValid(string? workerId) => workerId is not null && Pattern().IsMatch(workerId);

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,63}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
