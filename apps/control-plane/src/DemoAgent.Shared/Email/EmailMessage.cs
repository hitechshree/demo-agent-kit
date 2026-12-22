namespace DemoAgent.Shared.Email;

/// <summary>One email (brief, invitation): HTML body plus a plain-text alternative.</summary>
public sealed record EmailMessage(IReadOnlyList<string> To, string Subject, string Html, string Text);
