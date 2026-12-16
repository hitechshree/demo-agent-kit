using System.Globalization;
using System.Text.Json;

namespace DemoAgent.Core.Api.Jobs;

/// <summary>
/// Diff alerts (explore) and playbook breakage alerts (replay) derived from a job result (task 3.1 item 3). They are
/// stored on the job and logged; delivery to Slack/email goes through Integrations (task 3.3, ADR 0031).
/// </summary>
public static class JobAlerts
{
    public const int MaxAlerts = 50;

    public static IReadOnlyList<JobAlert> From(JsonElement? result)
    {
        if (result is not { ValueKind: JsonValueKind.Object } root)
        {
            return [];
        }

        var alerts = new List<JobAlert>();
        if (root.TryGetProperty("diff", out var diff) && diff.ValueKind == JsonValueKind.Object)
        {
            var added = Count(diff, "pages_added");
            var removed = Count(diff, "pages_removed");
            var changed = Count(diff, "pages_changed");
            if (added + removed + changed > 0)
            {
                alerts.Add(new JobAlert("map_diff", string.Create(CultureInfo.InvariantCulture,
                    $"The app changed since the published map: {added} new, {removed} missing, {changed} changed pages.")));
            }

            foreach (var key in Strings(diff, "playbooks_at_risk"))
            {
                alerts.Add(new JobAlert("playbook_at_risk", $"Playbook {key} uses a page the explorer no longer found.", key));
            }
        }

        foreach (var key in Strings(root, "broken"))
        {
            alerts.Add(new JobAlert("playbook_broken", $"Playbook {key} failed its nightly replay.", key));
        }

        return alerts.Take(MaxAlerts).ToList();
    }

    private static int Count(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array ? value.GetArrayLength() : 0;

    private static IEnumerable<string> Strings(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()![..Math.Min(120, v.GetString()!.Length)])
            : [];
}
