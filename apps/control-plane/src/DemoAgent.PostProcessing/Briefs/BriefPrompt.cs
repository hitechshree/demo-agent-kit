using System.Text.RegularExpressions;

namespace DemoAgent.PostProcessing.Briefs;

/// <summary>
/// The <c>brief</c> prompts of 05-prompts.md section 4, stored verbatim as <c>Prompts/brief/&lt;version&gt;.md</c>:
/// <c>v1</c> for widget and link sessions, <c>v2</c> for meeting sessions (ADR 0035). Variables are substituted in a
/// single pass, so text inside a value (the transcript) is never expanded again, and a missing variable is an error
/// (as Jinja2 StrictUndefined in the worker).
/// </summary>
public static partial class BriefPrompt
{
    public const string Name = "brief";
    public const string V1 = "v1";
    public const string V2 = "v2";
    public const string Version = V1;
    public const string PromptVersion = Name + "@" + V1;

    private static readonly Lazy<string> TemplateV1 = new(() => Load(V1));
    private static readonly Lazy<string> TemplateV2 = new(() => Load(V2));

    /// <summary><c>brief@&lt;version&gt;</c>, as stored in <c>core.briefs.prompt_version</c>.</summary>
    public static string VersionTag(string version) => Name + "@" + version;

    public static string Render(IReadOnlyDictionary<string, string> variables) => Render(V1, variables);

    public static string Render(string version, IReadOnlyDictionary<string, string> variables)
    {
        ArgumentNullException.ThrowIfNull(variables);
        return Variable().Replace(Template(version), m => variables.TryGetValue(m.Groups[1].Value, out var value)
            ? value
            : throw new InvalidOperationException($"Prompt variable '{m.Groups[1].Value}' is not set."));
    }

    private static string Template(string version) => version switch
    {
        V1 => TemplateV1.Value,
        V2 => TemplateV2.Value,
        _ => throw new ArgumentOutOfRangeException(nameof(version), version, "Unknown brief prompt version."),
    };

    private static string Load(string v)
    {
        using var stream = typeof(BriefPrompt).Assembly.GetManifestResourceStream($"DemoAgent.PostProcessing.Prompts.{Name}.{v}.md")
            ?? throw new InvalidOperationException("The brief prompt template is not embedded.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd();
    }

    [GeneratedRegex(@"\{\{\s*([a-z_]+)\s*\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex Variable();
}
