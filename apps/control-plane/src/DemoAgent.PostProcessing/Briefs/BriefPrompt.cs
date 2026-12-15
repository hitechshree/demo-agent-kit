using System.Text.RegularExpressions;

namespace DemoAgent.PostProcessing.Briefs;

/// <summary>
/// The <c>brief</c> prompt of 05-prompts.md section 4, stored verbatim as <c>Prompts/brief/v1.md</c>. Variables are
/// substituted in a single pass, so text inside a value (the transcript) is never expanded again, and a missing
/// variable is an error (as Jinja2 StrictUndefined in the worker).
/// </summary>
public static partial class BriefPrompt
{
    public const string Name = "brief";
    public const string Version = "v1";
    public const string PromptVersion = Name + "@" + Version;

    private static readonly Lazy<string> Template = new(() =>
    {
        using var stream = typeof(BriefPrompt).Assembly.GetManifestResourceStream($"DemoAgent.PostProcessing.Prompts.{Name}.{Version}.md")
            ?? throw new InvalidOperationException("The brief prompt template is not embedded.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd();
    });

    public static string Render(IReadOnlyDictionary<string, string> variables)
    {
        ArgumentNullException.ThrowIfNull(variables);
        return Variable().Replace(Template.Value, m => variables.TryGetValue(m.Groups[1].Value, out var value)
            ? value
            : throw new InvalidOperationException($"Prompt variable '{m.Groups[1].Value}' is not set."));
    }

    [GeneratedRegex(@"\{\{\s*([a-z_]+)\s*\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex Variable();
}
