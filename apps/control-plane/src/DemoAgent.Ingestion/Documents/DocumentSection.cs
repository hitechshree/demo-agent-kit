namespace DemoAgent.Ingestion.Documents;

/// <summary>Text under one heading path (["Pricing", "Enterprise"]); paragraphs are separated by blank lines.</summary>
internal sealed record DocumentSection(IReadOnlyList<string> HeadingPath, string Text);
