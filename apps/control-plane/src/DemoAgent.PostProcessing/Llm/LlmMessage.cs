namespace DemoAgent.PostProcessing.Llm;

/// <summary>One chat message: role <c>system</c>, <c>user</c> or <c>assistant</c>.</summary>
public sealed record LlmMessage(string Role, string Content);
