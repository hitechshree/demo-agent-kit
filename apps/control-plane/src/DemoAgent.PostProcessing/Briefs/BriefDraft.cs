using System.Text.Json.Nodes;

namespace DemoAgent.PostProcessing.Briefs;

/// <summary>
/// A brief before code adds ids and links (the model's view of brief.json). <see cref="Model"/> is the model id, or
/// <see cref="BriefFallback.ModelName"/> when the brief was built without the model.
/// </summary>
public sealed record BriefDraft(JsonObject Body, string Model, int Attempts)
{
    public bool FromModel => Model != BriefFallback.ModelName;
}
