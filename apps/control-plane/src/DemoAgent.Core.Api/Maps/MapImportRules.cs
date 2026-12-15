using System.Text.Json;
using System.Text.RegularExpressions;
using DemoAgent.Core.Api.Endpoints;

namespace DemoAgent.Core.Api.Maps;

/// <summary>
/// Checks the schema cannot express: unique keys and names, references to pages that exist, typed tool steps without
/// selectors or coordinates (hard rule 1), forbidden rule patterns that fit their kind, absolute login globs.
/// </summary>
internal static class MapImportRules
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);

    private static readonly Dictionary<string, (string[] Allowed, string[] Required)> RuleShapes = new(StringComparer.Ordinal)
    {
        ["url"] = (["glob"], ["glob"]),
        ["element"] = (["role", "name_regex", "testid"], []),
        ["request"] = (["method", "url_glob"], ["method", "url_glob"]),
    };

    public static Dictionary<string, string[]> Check(MapImportDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var errors = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var pageKeys = doc.Pages.Select(p => p.PageKey).ToHashSet(StringComparer.Ordinal);
        CheckLogin(doc, errors);
        CheckPages(doc.Pages, pageKeys, errors);
        CheckFeatures(doc.Features, pageKeys, errors);
        CheckRules(doc.ForbiddenRules, errors);
        CheckPlaybooks(doc.Playbooks, pageKeys, errors);
        return errors.ToDictionary(e => e.Key, e => e.Value.ToArray(), StringComparer.Ordinal);
    }

    private static void CheckLogin(MapImportDocument doc, Dictionary<string, List<string>> errors)
    {
        for (var i = 0; i < doc.LoginUrlGlobs.Count; i++)
        {
            if (!doc.LoginUrlGlobs[i].StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                && !doc.LoginUrlGlobs[i].StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                Add(errors, $"login_url_globs[{i}]", "Must be an absolute http(s) URL glob, e.g. {base_url}/login**.");
            }
        }
    }

    private static void CheckPages(IReadOnlyList<ImportPage> pages, HashSet<string> pageKeys,
        Dictionary<string, List<string>> errors)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < pages.Count; i++)
        {
            if (!seen.Add(pages[i].PageKey))
            {
                Add(errors, $"pages[{i}].page_key", $"Duplicate page_key '{pages[i].PageKey}'.");
            }

            if (pages[i].ReachSteps is { ValueKind: JsonValueKind.Array } steps)
            {
                CheckSteps(steps, pageKeys, $"pages[{i}].reach_steps", errors);
            }
        }
    }

    private static void CheckFeatures(IReadOnlyList<ImportFeature> features, HashSet<string> pageKeys,
        Dictionary<string, List<string>> errors)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < features.Count; i++)
        {
            if (!seen.Add(features[i].Name))
            {
                Add(errors, $"features[{i}].name", $"Duplicate feature name '{features[i].Name}'.");
            }

            var missing = features[i].PageKeys.Where(k => !pageKeys.Contains(k)).ToArray();
            if (missing.Length > 0)
            {
                Add(errors, $"features[{i}].page_keys", $"Unknown page_key: {string.Join(", ", missing)}.");
            }
        }
    }

    private static void CheckRules(IReadOnlyList<ImportForbiddenRule> rules, Dictionary<string, List<string>> errors)
    {
        for (var i = 0; i < rules.Count; i++)
        {
            var problem = RuleProblem(rules[i]);
            if (problem is not null)
            {
                Add(errors, $"forbidden_rules[{i}].pattern", problem);
            }
        }
    }

    /// <summary>Why a rule's pattern does not fit its kind, or null.</summary>
    internal static string? RuleProblem(ImportForbiddenRule rule)
    {
        var (allowed, required) = RuleShapes[rule.Kind];
        var names = rule.Pattern.EnumerateObject().Select(p => p.Name).ToArray();
        if (names.Any(n => !allowed.Contains(n, StringComparer.Ordinal)) || required.Any(r => !names.Contains(r, StringComparer.Ordinal)))
        {
            return $"A {rule.Kind} rule pattern has {string.Join(", ", required.Length > 0 ? required : allowed)}"
                + (required.Length > 0 ? "." : " (at least one).");
        }

        if (rule.Pattern.TryGetProperty("name_regex", out var regex) && !IsValidRegex(regex.GetString() ?? string.Empty))
        {
            return "name_regex is not a valid regular expression.";
        }

        return null;
    }

    private static bool IsValidRegex(string pattern)
    {
        try
        {
            _ = new Regex(pattern, RegexOptions.None, RegexTimeout);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static void CheckPlaybooks(IReadOnlyList<ImportPlaybook> playbooks, HashSet<string> pageKeys,
        Dictionary<string, List<string>> errors)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < playbooks.Count; i++)
        {
            if (!seen.Add(playbooks[i].Key))
            {
                Add(errors, $"playbooks[{i}].key", $"Duplicate playbook key '{playbooks[i].Key}'.");
            }

            CheckSteps(playbooks[i].Steps, pageKeys, $"playbooks[{i}].steps", errors);
        }
    }

    private static void CheckSteps(JsonElement steps, HashSet<string> pageKeys, string field,
        Dictionary<string, List<string>> errors)
    {
        if (PlaybookSteps.ContainsBannedKey(steps))
        {
            Add(errors, field, "Steps name elements by role and name, never selectors, scripts or coordinates.");
        }

        var missing = MapPublishRules.PageKeysOf(steps).Where(k => !pageKeys.Contains(k)).Distinct(StringComparer.Ordinal).ToArray();
        if (missing.Length > 0)
        {
            Add(errors, field, $"Unknown page_key: {string.Join(", ", missing)}.");
        }
    }

    private static void Add(Dictionary<string, List<string>> errors, string field, string message)
    {
        if (!errors.TryGetValue(field, out var list))
        {
            list = [];
            errors[field] = list;
        }

        list.Add(message);
    }
}
