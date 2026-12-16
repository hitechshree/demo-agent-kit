using System.Text.Json.Nodes;
using NJsonSchema;

namespace DemoAgent.PostProcessing.Briefs;

/// <summary>
/// The contract <c>brief.json</c> (copied into DemoAgent.Shared by gen-csharp.sh) with its sibling <c>$ref</c>s inlined,
/// and the model's view of it: the same schema without <c>brief_id</c>, <c>session_id</c>, <c>generated_at</c>,
/// <c>links</c> (05-prompts.md section 4), <c>meeting</c> and <c>buyer.participants</c> (ADR 0035), which code fills in.
/// </summary>
public sealed class BriefSchema
{
    public static readonly IReadOnlyList<string> CodeOwnedFields = ["brief_id", "session_id", "generated_at", "links", "meeting"];

    /// <summary>Code-owned field inside <c>buyer</c>: meeting participants are built from data, not by the model (ADR 0035).</summary>
    public const string ParticipantsField = "participants";
    private const string ResourcePrefix = "DemoAgent.Shared.Contracts.Schemas.";
    private readonly Lazy<Task<(JsonSchema Full, JsonSchema Model)>> _schemas;

    public BriefSchema()
    {
        FullJson = Inline(Load("brief.json"));
        ModelJson = WithoutCodeOwnedFields(FullJson);
        ModelSchemaText = ModelJson.ToJsonString();
        _schemas = new(async () => (await JsonSchema.FromJsonAsync(FullJson.ToJsonString()).ConfigureAwait(false),
            await JsonSchema.FromJsonAsync(ModelSchemaText).ConfigureAwait(false)));
    }

    public JsonObject FullJson { get; }

    public JsonObject ModelJson { get; }

    /// <summary>The schema text put into the prompt as <c>brief_schema_json</c>.</summary>
    public string ModelSchemaText { get; }

    /// <summary>Validation errors of a model answer (empty when valid).</summary>
    public async Task<IReadOnlyList<string>> ValidateModelOutputAsync(string json) =>
        Errors((await _schemas.Value.ConfigureAwait(false)).Model, json);

    /// <summary>Validation errors of a finished brief (empty when valid).</summary>
    public async Task<IReadOnlyList<string>> ValidateBriefAsync(string json) =>
        Errors((await _schemas.Value.ConfigureAwait(false)).Full, json);

    private static IReadOnlyList<string> Errors(JsonSchema schema, string json)
    {
        try
        {
            return [.. schema.Validate(json).Select(e => $"{e.Path}: {e.Kind}")];
        }
        catch (Newtonsoft.Json.JsonException)
        {
            return ["$: not valid JSON"];
        }
    }

    internal static JsonObject Load(string name)
    {
        using var stream = typeof(DemoAgent.Shared.Contracts.Brief).Assembly.GetManifestResourceStream(ResourcePrefix + name)
            ?? throw new InvalidOperationException($"Contract schema {name} is not embedded in DemoAgent.Shared.");
        return JsonNode.Parse(stream)?.AsObject() ?? throw new InvalidOperationException($"Contract schema {name} is empty.");
    }

    /// <summary>Replaces every <c>{"$ref": "x.json"}</c> with the embedded schema x.json (without its $schema/$id).</summary>
    internal static JsonObject Inline(JsonObject schema)
    {
        var copy = schema.DeepClone().AsObject();
        copy.Remove("$id");
        Replace(copy);
        return copy;
    }

    private static void Replace(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, child) in obj.ToList())
                {
                    if (child is JsonObject { Count: 1 } r && r["$ref"]?.GetValue<string>() is { } target
                        && target.EndsWith(".json", StringComparison.Ordinal) && !target.Contains('/', StringComparison.Ordinal))
                    {
                        var referenced = Load(target);
                        referenced.Remove("$schema");
                        referenced.Remove("$id");
                        obj[key] = referenced;
                        Replace(referenced);
                    }
                    else
                    {
                        Replace(child);
                    }
                }

                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    Replace(item);
                }

                break;
        }
    }

    private static JsonObject WithoutCodeOwnedFields(JsonObject full)
    {
        var model = full.DeepClone().AsObject();
        var properties = model["properties"]!.AsObject();
        foreach (var field in CodeOwnedFields)
        {
            properties.Remove(field);
        }

        properties["buyer"]?["properties"]?.AsObject().Remove(ParticipantsField);

        var required = model["required"]!.AsArray();
        foreach (var item in required.Where(r => CodeOwnedFields.Contains(r!.GetValue<string>())).ToList())
        {
            required.Remove(item);
        }

        return model;
    }
}
