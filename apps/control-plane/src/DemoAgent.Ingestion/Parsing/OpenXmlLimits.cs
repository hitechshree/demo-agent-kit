using DocumentFormat.OpenXml.Packaging;

namespace DemoAgent.Ingestion.Parsing;

/// <summary>Limits for untrusted Office files.</summary>
internal static class OpenXmlLimits
{
    public const long MaxCharactersInPart = 20_000_000;

    public static OpenSettings Settings => new() { MaxCharactersInPart = MaxCharactersInPart, AutoSave = false };
}
