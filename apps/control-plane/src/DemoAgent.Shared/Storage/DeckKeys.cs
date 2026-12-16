using System.Globalization;

namespace DemoAgent.Shared.Storage;

/// <summary>Object-store keys of a slide deck (ADR 0032): Core.Api stores the upload, Ingestion the slide images.</summary>
public static class DeckKeys
{
    public static string Prefix(Guid tenantId, Guid deckId) => $"tenant/{tenantId}/decks/{deckId}/";

    public static string Source(Guid tenantId, Guid deckId, string sourceType) =>
        Prefix(tenantId, deckId) + "source." + sourceType;

    public static string Slide(Guid tenantId, Guid deckId, int slideIndex) =>
        Prefix(tenantId, deckId) + string.Create(CultureInfo.InvariantCulture, $"slides/{slideIndex:D4}.png");
}
