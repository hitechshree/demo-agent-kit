using System.Text.Json;
using DemoAgent.Core.Api.Data.Entities;

namespace DemoAgent.Core.Api.Endpoints;

/// <summary>Publish checks (03-api.md 4.2): at least one page; every feature and published playbook page_key exists.</summary>
internal static class MapPublishRules
{
    public static Dictionary<string, string[]> Check(MapResponse map, IEnumerable<Playbook> publishedPlaybooks)
    {
        var problems = new Dictionary<string, string[]>();
        var keys = map.Pages.Select(p => p.PageKey).ToHashSet(StringComparer.Ordinal);
        if (keys.Count == 0)
        {
            problems["pages"] = ["A map needs at least one page."];
        }

        for (var i = 0; i < map.Features.Count; i++)
        {
            var missing = map.Features[i].PageKeys.Where(k => !keys.Contains(k)).ToArray();
            if (missing.Length > 0)
            {
                problems[$"features[{i}].page_keys"] = [$"Unknown page_key: {string.Join(", ", missing)}."];
            }
        }

        foreach (var playbook in publishedPlaybooks)
        {
            var missing = PageKeysOf(playbook.Steps.RootElement).Where(k => !keys.Contains(k)).Distinct().ToArray();
            if (missing.Length > 0)
            {
                problems[$"playbooks.{playbook.Id}"] = [$"Playbook '{playbook.Intent}' uses unknown page_key: {string.Join(", ", missing)}."];
            }
        }

        return problems;
    }

    /// <summary><c>args.page_key</c> of every step.</summary>
    public static IEnumerable<string> PageKeysOf(JsonElement steps)
    {
        if (steps.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (var step in steps.EnumerateArray())
        {
            if (step.ValueKind == JsonValueKind.Object && step.TryGetProperty("args", out var args)
                && args.ValueKind == JsonValueKind.Object && args.TryGetProperty("page_key", out var key)
                && key.ValueKind == JsonValueKind.String)
            {
                yield return key.GetString()!;
            }
        }
    }
}
