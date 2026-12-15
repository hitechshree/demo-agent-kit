namespace DemoAgent.Core.Api.Api;

/// <summary>Shared validation rules.</summary>
internal static class Validation
{
    /// <summary>BCP 47 primary language with optional region, e.g. <c>en</c>, <c>hi</c>, <c>pt-BR</c>.</summary>
    public const string LanguagePattern = "^[a-z]{2,3}(-[A-Z]{2})?$";

    public const string PageKeyPattern = @"^[a-z0-9_]+(\.[a-z0-9_]+)*$";

    public static readonly string[] Tones = ["friendly_professional", "formal", "casual"];

    /// <summary>Any absolute http(s) URL; for URLs the platform will fetch, use <see cref="UrlPolicy"/>.</summary>
    public static bool IsHttpUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}
