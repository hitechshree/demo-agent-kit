using System.Text.Json;

namespace DemoAgent.Core.Api.Decks;

/// <summary>
/// Persona option "start meetings with slides N..M" (ADR 0032): the worker presents slides <c>FromSlide</c> to
/// <c>ToSlide</c> (1-based, inclusive, as admins number them) of the deck before it switches to the product.
/// Stored in <c>core.personas.meeting_slides</c> as <c>{deck_id, from_slide, to_slide}</c>.
/// </summary>
internal sealed record MeetingSlidesOption(Guid DeckId, int FromSlide, int ToSlide)
{
    public const int MaxSlides = 30;

    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public JsonDocument ToDocument() => JsonSerializer.SerializeToDocument(this, Options);

    /// <summary>The stored option, or null when unset or not in the expected shape (never throws on old data).</summary>
    public static MeetingSlidesOption? From(JsonDocument? document)
    {
        if (document is null || document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        try
        {
            var option = document.RootElement.Deserialize<MeetingSlidesOption>(Options);
            return option is { FromSlide: >= 1 } && option.ToSlide >= option.FromSlide && option.DeckId != Guid.Empty ? option : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
