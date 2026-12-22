using System.Text.Json;
using System.Text.Json.Nodes;
using DemoAgent.PostProcessing.Llm;

namespace DemoAgent.PostProcessing.Briefs;

/// <summary>
/// Asks the strong model for the brief (05-prompts.md section 4) and validates the answer against the model's view of
/// brief.json. A non-JSON or invalid answer is retried once with the validation errors; if that fails too, or the model
/// cannot be reached, or the buyer never spoke, the brief is built without the model (<see cref="BriefFallback"/>).
/// </summary>
public sealed partial class BriefGenerator(ILlmClient llm, BriefSchema schema, ILogger<BriefGenerator> logger)
{
    public const int MaxAttempts = 2;
    private const int MaxErrorsInRetry = 10;
    internal const string WriteNow = "Write the brief now as one JSON object matching the schema.";

    public async Task<BriefDraft> GenerateAsync(BriefRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.BuyerTurns == 0)
        {
            return new BriefDraft(BriefFallback.Build(request, BriefFallback.NoSpeechReason), BriefFallback.ModelName, 0);
        }

        var prompt = BriefPrompt.Render(request.PromptVersion, BriefInputs.Variables(request, schema.ModelSchemaText));
        // The template is the system prompt, so its security section governs the untrusted_* tags (hard rule 5).
        var messages = new List<LlmMessage> { new("system", prompt), new("user", WriteNow) };
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            string answer;
            try
            {
                answer = await llm.CompleteJsonAsync(messages, ct).ConfigureAwait(false);
            }
            catch (LlmException ex)
            {
                LogModelFailed(request.Session.SessionId, attempt, ex.Message);
                return Fallback(request, "model unavailable", attempt);
            }

            var (body, errors) = await CheckAsync(answer).ConfigureAwait(false);
            if (body is not null)
            {
                return new BriefDraft(body, llm.Model, attempt);
            }

            LogInvalid(request.Session.SessionId, attempt, string.Join("; ", errors.Take(3)));
            messages.Add(new LlmMessage("assistant", answer));
            messages.Add(new LlmMessage("user",
                "Your reply did not match the schema: " + string.Join("; ", errors.Take(MaxErrorsInRetry))
                + ". Reply again with only the corrected JSON object."));
        }

        return Fallback(request, "model output invalid", MaxAttempts);
    }

    /// <summary>The answer as a JSON object when it is valid, else the reasons.</summary>
    internal async Task<(JsonObject? Body, IReadOnlyList<string> Errors)> CheckAsync(string answer)
    {
        var json = ExtractObject(answer);
        if (json is null)
        {
            return (null, ["$: the reply is not a JSON object"]);
        }

        var errors = await schema.ValidateModelOutputAsync(json).ConfigureAwait(false);
        if (errors.Count > 0)
        {
            return (null, errors);
        }

        try
        {
            return (JsonNode.Parse(json)!.AsObject(), []);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return (null, ["$: the reply is not a JSON object"]);
        }
    }

    /// <summary>The outermost <c>{...}</c> of the answer (models sometimes wrap JSON in prose or code fences).</summary>
    internal static string? ExtractObject(string answer)
    {
        var start = answer.IndexOf('{', StringComparison.Ordinal);
        var end = answer.LastIndexOf('}');
        return start >= 0 && end > start ? answer[start..(end + 1)] : null;
    }

    private BriefDraft Fallback(BriefRequest request, string reason, int attempts)
    {
        LogFallback(request.Session.SessionId, reason);
        return new BriefDraft(BriefFallback.Build(request, reason), BriefFallback.ModelName, attempts);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Brief model call for session {SessionId} failed on attempt {Attempt}: {Error}")]
    private partial void LogModelFailed(Guid sessionId, int attempt, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Brief for session {SessionId} failed the schema on attempt {Attempt}: {Errors}")]
    private partial void LogInvalid(Guid sessionId, int attempt, string errors);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Brief for session {SessionId} built without the model ({Reason})")]
    private partial void LogFallback(Guid sessionId, string reason);
}
