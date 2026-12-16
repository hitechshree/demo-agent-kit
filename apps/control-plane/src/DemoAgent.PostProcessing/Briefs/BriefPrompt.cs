using System.Text.RegularExpressions;

namespace DemoAgent.PostProcessing.Briefs;

/// <summary>
/// The <c>brief</c> prompts of 05-prompts.md section 4, stored verbatim as <c>Prompts/brief/&lt;version&gt;.md</c>:
/// <c>v1</c>/<c>v3</c> for widget and link sessions, <c>v2</c>/<c>v4</c> for meeting sessions (ADR 0035). v3 and v4
/// (ADR 0046) wrap the transcript, events and participant names in <c>untrusted_*</c> tags and are the defaults; v1
/// and v2 stay as released. Variables are substituted in a
/// single pass, so text inside a value (the transcript) is never expanded again, and a missing variable is an error
/// (as Jinja2 StrictUndefined in the worker).
/// </summary>
public static partial class BriefPrompt
{
    public const string Name = "brief";
    public const string V1 = "v1";
    public const string V2 = "v2";
    public const string V3 = "v3";
    public const string V4 = "v4";

    /// <summary>Default version for widget and link sessions.</summary>
    public const string Version = V3;

    /// <summary>Default version for meeting sessions.</summary>
    public const string MeetingVersion = V4;

    public const string PromptVersion = Name + "@" + Version;

    private static readonly Lazy<string> TemplateV1 = new(() => Load(V1));
    private static readonly Lazy<string> TemplateV2 = new(() => Load(V2));
    private static readonly Lazy<string> TemplateV3 = new(() => Load(V3));
    private static readonly Lazy<string> TemplateV4 = new(() => Load(V4));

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
        V3 => TemplateV3.Value,
        V4 => TemplateV4.Value,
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
