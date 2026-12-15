using System.Text.RegularExpressions;
using NJsonSchema;
using NJsonSchema.Validation;

namespace DemoAgent.Core.Api.Maps;

/// <summary>
/// Validates an import document against packages/contracts/schemas/api/product_map_import.json (copied by
/// <c>make contracts</c> into Contracts/ and embedded, because the Docker build context is apps/control-plane).
/// Errors are keyed by field path (<c>pages[0].page_key</c>) for the RFC 9457 <c>errors</c> member.
/// </summary>
internal sealed partial class MapImportSchema
{
    public const string ResourceName = "product_map_import.schema.json";

    private static readonly Lazy<MapImportSchema> Instance = new(() => new MapImportSchema(LoadText()));

    private readonly JsonSchema _schema;

    public MapImportSchema(string schemaJson)
    {
        _schema = JsonSchema.FromJsonAsync(schemaJson).GetAwaiter().GetResult();
    }

    /// <summary>The embedded schema, parsed once (immutable afterwards).</summary>
    public static MapImportSchema Shared => Instance.Value;

    public static string LoadText()
    {
        var assembly = typeof(MapImportSchema).Assembly;
        var name = assembly.GetManifestResourceNames().Single(n => n.EndsWith("." + ResourceName, StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>Field path to messages; empty when the document is valid.</summary>
    public Dictionary<string, string[]> Validate(string json)
    {
        var errors = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        ICollection<ValidationError> found;
        try
        {
            found = _schema.Validate(json);
        }
        catch (Newtonsoft.Json.JsonException)
        {
            return new Dictionary<string, string[]>(StringComparer.Ordinal) { ["body"] = ["The document is not valid JSON."] };
        }

        foreach (var error in found)
        {
            Collect(error, errors);
        }

        return errors.ToDictionary(e => e.Key, e => e.Value.Distinct(StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);
    }

    private static void Collect(ValidationError error, Dictionary<string, List<string>> errors)
    {
        // A failed "oneOf: [null, check]" reports why the non-null branch failed; that is the useful message.
        if (error is ChildSchemaValidationError child && child.Errors.Count > 0)
        {
            var nested = child.Errors.Values.SelectMany(e => e).Where(e => e.Kind != ValidationErrorKind.NullExpected).ToList();
            if (nested.Count > 0)
            {
                nested.ForEach(e => Collect(e, errors));
                return;
            }
        }

        var field = FieldOf(error);
        if (!errors.TryGetValue(field, out var list))
        {
            list = [];
            errors[field] = list;
        }

        list.Add(MessageOf(error));
    }

    /// <summary><c>#/pages[0].page_key</c> -> <c>pages[0].page_key</c>; the document root is <c>body</c>.</summary>
    internal static string FieldOf(ValidationError error)
    {
        var path = (error.Path ?? string.Empty).TrimStart('#').TrimStart('/');
        return path.Length == 0 ? "body" : path;
    }

    internal static string MessageOf(ValidationError error) => error.Kind switch
    {
        ValidationErrorKind.PropertyRequired => "This field is required.",
        ValidationErrorKind.NoAdditionalPropertiesAllowed => "This field is not part of the import format.",
        ValidationErrorKind.PatternMismatch => "Must use lower-case letters, digits and underscores, dot-separated (e.g. reports.sales).",
        ValidationErrorKind.NotInEnumeration => "Not one of the allowed values.",
        ValidationErrorKind.StringTooShort => "Must not be empty.",
        ValidationErrorKind.StringTooLong => "Is too long.",
        ValidationErrorKind.TooFewItems => "Has too few items.",
        ValidationErrorKind.TooManyItems => "Has too many items.",
        ValidationErrorKind.TooFewProperties => "Has too few properties.",
        ValidationErrorKind.TooManyProperties => "Has too many properties.",
        ValidationErrorKind.NumberTooSmall => "Is too small.",
        ValidationErrorKind.NumberTooBig or ValidationErrorKind.IntegerTooBig => "Is too big.",
        _ => Words().Replace(error.Kind.ToString(), " $1").Trim() + ".",
    };

    [GeneratedRegex("([A-Z])")]
    private static partial Regex Words();
}
