using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DemoAgent.Meetings.Transport;

/// <summary>
/// Recall.ai bots (ADR 0024), built from the public API reference without a key: <c>POST /api/v1/bot/</c> with the stage
/// page as the bot's camera (Output Media, a webpage), <c>POST /api/v1/bot/{id}/leave_call/</c>, header
/// <c>Authorization: Token &lt;key&gt;</c>. Not retried: creating a bot is not idempotent. Errors carry the HTTP status
/// only. Live verification needs a key (HUMAN-TODO).
/// </summary>
public sealed class RecallMeetingTransport(HttpClient http) : IMeetingTransport
{
    public const string Name = "recall";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string ProviderName => Name;

    /// <summary>https://&lt;region&gt;.recall.ai/ (default us-east-1).</summary>
    public static Uri BaseAddress(string? region)
    {
        var name = string.IsNullOrWhiteSpace(region) ? "us-east-1" : region.Trim().ToLowerInvariant();
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^[a-z]{2}-[a-z]+-[0-9]$"))
        {
            throw new InvalidOperationException("RECALL_REGION must look like us-east-1.");
        }

        return new Uri($"https://{name}.recall.ai/");
    }

    public async Task<string> CreateBotAsync(BotJoinRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var body = new CreateBot(
            request.MeetingUrl,
            request.BotName,
            new OutputMedia(new WebpageOutput("webpage", new WebpageConfig(request.StageUrl.AbsoluteUri))),
            new Dictionary<string, string> { ["meeting_bot_id"] = request.MeetingBotId.ToString() });
        using var response = await http.PostAsJsonAsync("api/v1/bot/", body, Json, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw Failure("create bot", response.StatusCode);
        }

        var created = await response.Content.ReadFromJsonAsync<CreatedBot>(Json, ct).ConfigureAwait(false);
        return created?.Id is { Length: > 0 and <= 200 } id
            ? id
            : throw new MeetingTransportException("Recall create bot returned no bot id.");
    }

    public async Task LeaveAsync(string providerBotId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerBotId);
        var path = $"api/v1/bot/{Uri.EscapeDataString(providerBotId)}/leave_call/";
        using var response = await http.PostAsync(path, content: null, ct).ConfigureAwait(false);
        // 400/404/409: the bot is not in a call any more (already left or never admitted).
        if (!response.IsSuccessStatusCode
            && response.StatusCode is not (HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.Conflict))
        {
            throw Failure("leave call", response.StatusCode);
        }
    }

    private static MeetingTransportException Failure(string operation, HttpStatusCode status) =>
        new($"Recall {operation} failed with HTTP {(int)status}.");

    private sealed record CreateBot(string MeetingUrl, string BotName, OutputMedia OutputMedia,
        IReadOnlyDictionary<string, string> Metadata);

    private sealed record OutputMedia(WebpageOutput Camera);

    private sealed record WebpageOutput(string Kind, WebpageConfig Config);

    private sealed record WebpageConfig(string Url);

    private sealed record CreatedBot(string? Id);
}
