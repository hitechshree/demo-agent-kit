using System.Text.RegularExpressions;
using DemoAgent.PostProcessing.Transcripts;
using DemoAgent.Shared.Security;

namespace DemoAgent.PostProcessing.Meetings;

/// <summary>
/// Per-participant facts for a meeting brief (ADR 0035), from <c>meetings.participants</c> and the session's final
/// human utterances:
/// <list type="bullet">
/// <item>An utterance belongs to the participant whose <c>provider_participant_id</c> equals its <c>participant_id</c>,
/// else to the participant whose display name equals its speaker label (case and spacing ignored), else to a
/// participant made from the label alone ("Participant" when there is none).</item>
/// <item>Talk time = the provider-measured <c>talk_time_s</c> when it is above 0, else the sum of the utterances'
/// <c>duration_ms</c> when the worker sent them, else an estimate of <see cref="WordsPerSecond"/> words per second.</item>
/// <item>Questions: <see cref="QuestionDetector"/>, unique per participant, at most <see cref="MaxQuestions"/>.</item>
/// <item>The bot itself (a row named like the bot that never spoke as a participant) is left out. Emails are masked.</item>
/// </list>
/// Ordered by talk time, then name; at most <see cref="MaxParticipants"/>.
/// </summary>
public static partial class ParticipantStats
{
    public const double WordsPerSecond = 2.5;
    public const int MaxParticipants = 50;
    public const int MaxQuestions = 10;
    private const int MaxNameChars = 100;
    private const string UnknownName = "Participant";

    public static IReadOnlyList<ParticipantSummary> Build(IReadOnlyList<MeetingParticipantRow> rows, IEnumerable<RawUtterance> utterances,
        string? agentName, string? botName)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(utterances);
        var people = rows.Select(r => new Tally(r)).ToList();
        foreach (var u in utterances.Where(u => u.Actor is TranscriptCleaner.ParticipantActor or TranscriptCleaner.VisitorActor)
                     .OrderBy(u => u.Ts))
        {
            var text = Whitespace().Replace(u.Text ?? "", " ").Trim();
            if (text.Length == 0)
            {
                continue;
            }

            var tally = Find(people, u) ?? Add(people, u);
            tally.Add(u, text, agentName);
        }

        return [.. people.Where(p => !IsBot(p, botName ?? agentName))
            .Select(p => p.Summary())
            .OrderByDescending(p => p.TalkTimeSeconds).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Take(MaxParticipants)];
    }

    /// <summary>Talk time estimated from the words of an utterance.</summary>
    public static double EstimateSeconds(string text) => Word().Count(text ?? "") / WordsPerSecond;

    private static Tally? Find(List<Tally> people, RawUtterance u)
    {
        if (u.ParticipantId is { Length: > 0 } id
            && people.FirstOrDefault(p => string.Equals(p.ProviderId, id, StringComparison.Ordinal)) is { } byId)
        {
            return byId;
        }

        var key = Key(u.SpeakerName);
        return key.Length == 0 ? people.FirstOrDefault(p => p.Key.Length == 0 && p.Row is null)
            : people.FirstOrDefault(p => p.Key == key && (p.ProviderId is null || u.ParticipantId is null));
    }

    private static Tally Add(List<Tally> people, RawUtterance u)
    {
        var tally = new Tally(u.ParticipantId, Name(u.SpeakerName));
        people.Add(tally);
        return tally;
    }

    private static bool IsBot(Tally p, string? botName) =>
        p.Turns == 0 && botName is { Length: > 0 } && p.Key == Key(botName);

    private static string Name(string? speaker)
    {
        var name = Whitespace().Replace(speaker ?? "", " ").Trim();
        return name.Length == 0 ? UnknownName : name.Length > MaxNameChars ? name[..MaxNameChars] : name;
    }

    private static string Key(string? name) => Whitespace().Replace(name ?? "", " ").Trim().ToUpperInvariant();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"[\p{L}\p{N}']+", RegexOptions.CultureInvariant)]
    private static partial Regex Word();

    /// <summary>Running totals of one participant (local to one <see cref="Build"/> call).</summary>
    private sealed class Tally
    {
        private readonly List<string> _questions = [];
        private double _estimatedSeconds;
        private double _measuredMs;
        private bool _hasDurations;

        public Tally(MeetingParticipantRow row)
        {
            Row = row;
            ProviderId = row.ProviderParticipantId;
            DisplayName = Name(row.DisplayName);
            Key = Key(row.DisplayName);
        }

        public Tally(string? providerId, string name)
        {
            ProviderId = providerId;
            DisplayName = name;
            Key = name == UnknownName ? "" : Key(name);
        }

        public MeetingParticipantRow? Row { get; }

        public string? ProviderId { get; }

        public string DisplayName { get; }

        public string Key { get; }

        public int Turns { get; private set; }

        public void Add(RawUtterance u, string text, string? agentName)
        {
            Turns++;
            if (u.DurationMs is > 0 and < 3_600_000)
            {
                _hasDurations = true;
                _measuredMs += u.DurationMs.Value;
            }

            _estimatedSeconds += EstimateSeconds(text);
            foreach (var q in QuestionDetector.Questions(text, agentName))
            {
                if (_questions.Count < MaxQuestions && !_questions.Contains(q, StringComparer.OrdinalIgnoreCase))
                {
                    _questions.Add(q);
                }
            }
        }

        public ParticipantSummary Summary()
        {
            var seconds = Row is { TalkTimeSeconds: > 0 } r ? r.TalkTimeSeconds
                : _hasDurations ? (int)Math.Round(_measuredMs / 1000, MidpointRounding.AwayFromZero)
                : (int)Math.Round(_estimatedSeconds, MidpointRounding.AwayFromZero);
            return new ParticipantSummary(PiiMask.Text(DisplayName), Row?.Email is { Length: > 0 } email ? PiiMask.Email(email) : null,
                Row?.IsHost ?? false, seconds, Turns, [.. _questions]);
        }
    }
}
