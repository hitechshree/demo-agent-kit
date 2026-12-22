using DemoAgent.Core.Api.Maps;

namespace DemoAgent.Core.Api.Seed;

/// <summary>Seed/fixture-app.seed.json: the fixture app's map in the import format v1 (ADR 0021).</summary>
internal static class SeedFile
{
    public static string LoadText()
    {
        var assembly = typeof(SeedFile).Assembly;
        var name = assembly.GetManifestResourceNames().Single(n => n.EndsWith("fixture-app.seed.json", StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>The validated document with <c>{base_url}</c> resolved to <paramref name="baseUrl"/>.</summary>
    public static MapImportDocument Load(string baseUrl) => MapImporter.Parse(LoadText(), baseUrl);
}
