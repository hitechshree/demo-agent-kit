using DemoAgent.Ingestion.Slides;

namespace DemoAgent.Ingestion.Data;

/// <summary>A rendered slide to store: its 0-based index, the PNG's object-store key and its text.</summary>
public sealed record NewSlide(int SlideIndex, string ImageKey, SlideText Text);
