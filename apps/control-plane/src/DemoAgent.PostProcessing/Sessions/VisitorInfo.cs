namespace DemoAgent.PostProcessing.Sessions;

/// <summary>The visitor of a session. Personal data: the email is only ever used masked (hard rule 12).</summary>
public sealed record VisitorInfo(Guid Id, string? Name, string? Email, string? Company, string? Role);
