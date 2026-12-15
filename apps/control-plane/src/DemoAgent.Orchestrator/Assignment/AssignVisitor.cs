namespace DemoAgent.Orchestrator.Assignment;

/// <summary>Visitor details for the worker (qualification and greeting). Never logged (hard rule 12).</summary>
public sealed record AssignVisitor(Guid? VisitorId, string? Name, string? Email, string? Company);
