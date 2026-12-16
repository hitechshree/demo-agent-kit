using System.Text.Json;
using DemoAgent.PostProcessing.Sessions;
using DemoAgent.Shared.Storage;

namespace DemoAgent.PostProcessing.Transcripts;

/// <summary>
/// Raw utterances of a session: the worker's <c>transcript.json</c> artefact when its ref lies under the session's own
/// folder (<c>tenants/&lt;tenant&gt;/sessions/&lt;session&gt;/</c>) and can be read, otherwise the <c>utterance.final</c>
/// events in <c>core.session_events</c> (the same text, since the worker builds the artefact from those events).
/// Interruptions always come from the events.
/// </summary>
public sealed partial class TranscriptSource(IObjectStore objects, ILogger<TranscriptSource> logger)
{
    public const long MaxTranscriptBytes = 5 * 1024 * 1024;
    private const string UtteranceFinal = "utterance.final";
    private const string UtteranceInterrupted = "utterance.interrupted";

    public async Task<(IReadOnlyList<RawUtterance> Utterances, IReadOnlyList<Interruption> Interruptions)> LoadAsync(
        SessionContext session, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        var interruptions = session.Events
            .Where(e => e.Type == UtteranceInterrupted && e.TurnId is not null && e.Number("spoken_chars") is not null)
            .Select(e => new Interruption(e.TurnId!, e.Number("spoken_chars")!.Value)).ToList();
        var fromArtefact = await FromArtefactAsync(session, ct).ConfigureAwait(false);
        return (fromArtefact ?? FromEvents(session.Events), interruptions);
    }

    public static IReadOnlyList<RawUtterance> FromEvents(IEnumerable<StoredEvent> events) =>
        [.. events.Where(e => e.Type == UtteranceFinal)
            .Select(e => new RawUtterance(e.Ts, e.TurnId, e.Actor, e.Text("text") ?? "", e.Text("language"), e.Text("speaker_name"),
                e.Text("participant_id"), e.Number("duration_ms")))];

    /// <summary>Parses transcript.json (<c>{"turns": [{ts, turn_id, actor, text, language, speaker_name}]}</c>); null when malformed.</summary>
    public static IReadOnlyList<RawUtterance>? Parse(ReadOnlySpan<byte> json)
    {
        try
        {
            var reader = new Utf8JsonReader(json);
            using var doc = JsonDocument.ParseValue(ref reader);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("turns", out var turns)
                || turns.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var result = new List<RawUtterance>();
            foreach (var t in turns.EnumerateArray())
            {
                if (t.ValueKind != JsonValueKind.Object || Str(t, "actor") is not { } actor
                    || Str(t, "ts") is not { } ts || !DateTimeOffset.TryParse(ts, System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal, out var at))
                {
                    continue;
                }

                result.Add(new RawUtterance(at, Str(t, "turn_id"), actor, Str(t, "text") ?? "", Str(t, "language"), Str(t, "speaker_name"),
                    Str(t, "participant_id"), Int(t, "duration_ms")));
            }

            return result;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static bool IsOwnRef(string? reference, Guid tenantId, Guid sessionId) =>
        reference is { Length: > 0 and <= 500 } r
        && r.StartsWith($"tenants/{tenantId:D}/sessions/{sessionId:D}/", StringComparison.Ordinal)
        && !r.Contains("..", StringComparison.Ordinal) && !r.Contains('\\', StringComparison.Ordinal);

    private async Task<IReadOnlyList<RawUtterance>?> FromArtefactAsync(SessionContext session, CancellationToken ct)
    {
        if (!IsOwnRef(session.TranscriptRef, session.TenantId, session.SessionId))
        {
            return null;
        }

        try
        {
            var stream = await objects.GetAsync(session.TranscriptRef!, ct).ConfigureAwait(false);
            if (stream is null)
            {
                LogArtefactMissing(session.SessionId);
                return null;
            }

            await using (stream.ConfigureAwait(false))
            {
                using var buffer = new MemoryStream();
                var chunk = new byte[81920];
                int read;
                while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
                {
                    if (buffer.Length + read > MaxTranscriptBytes)
                    {
                        LogArtefactUnusable(session.SessionId, "too large");
                        return null;
                    }

                    buffer.Write(chunk, 0, read);
                }

                var parsed = Parse(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
                if (parsed is null)
                {
                    LogArtefactUnusable(session.SessionId, "malformed");
                }

                return parsed;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            LogArtefactUnusable(session.SessionId, ex.GetType().Name);
            return null;
        }
    }

    private static int? Int(JsonElement e, string key) =>
        e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;

    private static string? Str(JsonElement e, string key) =>
        e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    [LoggerMessage(Level = LogLevel.Information, Message = "Transcript artefact of session {SessionId} not found; using events")]
    private partial void LogArtefactMissing(Guid sessionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Transcript artefact of session {SessionId} unusable ({Reason}); using events")]
    private partial void LogArtefactUnusable(Guid sessionId, string reason);
}
