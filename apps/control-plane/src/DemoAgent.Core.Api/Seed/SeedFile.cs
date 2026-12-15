using System.Text.Json;
using System.Text.Json.Nodes;

namespace DemoAgent.Core.Api.Seed;

/// <summary>Shape of Seed/fixture-app.seed.json.</summary>
internal sealed record SeedFile(
    IReadOnlyList<SeedPage> Pages, IReadOnlyList<SeedFeature> Features, IReadOnlyList<SeedPlaybook> Playbooks)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Skip,
    };

    public static SeedFile Load()
    {
        var assembly = typeof(SeedFile).Assembly;
        var name = assembly.GetManifestResourceNames().Single(n => n.EndsWith("fixture-app.seed.json", StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(name)!;
        return JsonSerializer.Deserialize<SeedFile>(stream, Options)
            ?? throw new InvalidOperationException("Seed file is empty.");
    }
}

internal sealed record SeedPage(string Key, string UrlPattern, string Title, string Purpose);

internal sealed record SeedFeature(
    string Name, IReadOnlyList<string> PageKeys, string Description, IReadOnlyList<string> TalkingPoints, int Priority);

internal sealed record SeedPlaybook(
    string Key, string Intent, IReadOnlyList<string> TriggerPhrases, JsonArray Steps, JsonObject SuccessCheck);
