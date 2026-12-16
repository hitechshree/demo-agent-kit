using System.Collections;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DemoAgent.Shared.Security;

namespace DemoAgent.Core.Api.Audit;

/// <summary>
/// Turns entity values into audit JSON without secrets (ADR 0045): a field or JSON key whose name looks secret is
/// replaced by <see cref="Redacted"/>, URLs lose user info, query and fragment, emails and phone numbers are masked
/// (hard rule 12), long strings and arrays are cut.
/// </summary>
internal static class AuditRedactor
{
    public const string Redacted = "[redacted]";
    public const int MaxStringLength = 300;
    public const int MaxItems = 50;
    private const int MaxDepth = 8;

    // Compared against the name in lower case without separators, so "api_key", "apiKey" and "API-KEY" all match.
    private static readonly string[] SecretMarkers =
    [
        "password", "passwd", "passphrase", "passcode", "secret", "token", "credential", "apikey", "privatekey",
        "accesskey", "signingkey", "widgetkey", "hash", "cookie", "authorization", "bearer", "sessionkey",
    ];

    /// <summary>True when a field or key named <paramref name="name"/> may hold a secret (also *_enc columns).</summary>
    public static bool IsSecretName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var normalized = new string([.. name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);
        return normalized.EndsWith("enc", StringComparison.Ordinal)
            || SecretMarkers.Any(marker => normalized.Contains(marker, StringComparison.Ordinal));
    }

    /// <summary>The audit form of <paramref name="value"/> stored in a field named <paramref name="name"/>.</summary>
    public static JsonNode? Value(string name, object? value)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (value is null)
        {
            return null;
        }

        return IsSecretName(name) ? JsonValue.Create(Redacted) : Plain(value, 0);
    }

    /// <summary>A string with masked personal data and a URL without user info or query, cut to the maximum length.</summary>
    public static string Text(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var text = StripUrl(value);
        text = PiiMask.Text(text);
        return text.Length <= MaxStringLength ? text : string.Concat(text.AsSpan(0, MaxStringLength), "...");
    }

    private static JsonNode? Plain(object value, int depth) => value switch
    {
        string s => JsonValue.Create(Text(s)),
        JsonDocument document => Json(document.RootElement, depth),
        JsonElement element => Json(element, depth),
        bool b => JsonValue.Create(b),
        Guid g => JsonValue.Create(g),
        DateTimeOffset d => JsonValue.Create(d.ToString("O", CultureInfo.InvariantCulture)),
        DateTime d => JsonValue.Create(d.ToString("O", CultureInfo.InvariantCulture)),
        int or long or short or decimal or double or float => JsonValue.Create(Convert.ToDecimal(value, CultureInfo.InvariantCulture)),
        Enum e => JsonValue.Create(e.ToString()),
        IEnumerable items => Items(items.Cast<object?>(), depth),
        _ => JsonValue.Create(value.GetType().Name),
    };

    private static JsonArray Items(IEnumerable<object?> items, int depth)
    {
        var array = new JsonArray();
        foreach (var item in items.Take(MaxItems))
        {
            array.Add(item is null ? null : Plain(item, depth + 1));
        }

        return array;
    }

    private static JsonNode? Json(JsonElement element, int depth)
    {
        if (depth > MaxDepth)
        {
            return JsonValue.Create("...");
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var obj = new JsonObject();
                foreach (var property in element.EnumerateObject().Take(MaxItems))
                {
                    obj[property.Name] = IsSecretName(property.Name) ? JsonValue.Create(Redacted) : Json(property.Value, depth + 1);
                }

                return obj;
            case JsonValueKind.Array:
                var array = new JsonArray();
                foreach (var item in element.EnumerateArray().Take(MaxItems))
                {
                    array.Add(Json(item, depth + 1));
                }

                return array;
            case JsonValueKind.String:
                return JsonValue.Create(Text(element.GetString() ?? string.Empty));
            case JsonValueKind.Null or JsonValueKind.Undefined:
                return null;
            default:
                return JsonNode.Parse(element.GetRawText());
        }
    }

    /// <summary>An absolute URL keeps scheme, host, port and path; user info, query and fragment can hold tokens.</summary>
    private static string StripUrl(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps
            && uri.Scheme != "wss" && uri.Scheme != "ws"))
        {
            return value;
        }

        var hidden = uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0;
        if (!hidden)
        {
            return value;
        }

        var bare = uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
        return bare + "?" + Redacted;
    }
}
