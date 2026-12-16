namespace DemoAgent.PostProcessing.Delivery;

/// <summary>One brief email: HTML body plus a plain-text alternative.</summary>
public sealed record EmailMessage(IReadOnlyList<string> To, string Subject, string Html, string Text);
