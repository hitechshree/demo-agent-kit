extern alias postprocessing;

using System.Text;
using DemoAgent.Shared.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using postprocessing::DemoAgent.PostProcessing.Transcripts;

namespace DemoAgent.UnitTests.PostProcessing;

public sealed class TranscriptTests
{
    private static readonly SpeakerLabels Labels = new("Ava", "Priya S");

    private static RawUtterance U(int second, string actor, string text, string? turn = null, string? speaker = null) =>
        new(PpData.Start.AddSeconds(second), turn, actor, text, "en", speaker);

    [Fact]
    public void Fragments_of_one_speaker_are_merged_and_labelled()
    {
        var turns = TranscriptCleaner.Clean(
        [
            U(1, "agent", "Hi, I'm Ava.", "t_1"),
            U(5, "visitor", "show me", "t_2"),
            U(6, "visitor", "the  sales\nreports", "t_2"),
            U(30, "visitor", "And exports?", "t_3"),
            U(31, "agent", "Sure.", "t_3"),
        ], [], Labels);

        Assert.Equal(4, turns.Count);
        Assert.Equal(("Ava", "Hi, I'm Ava."), (turns[0].Speaker, turns[0].Text));
        Assert.Equal(("Priya S", "show me the sales reports"), (turns[1].Speaker, turns[1].Text));
        Assert.True(turns[1].IsBuyer);
        Assert.Equal("And exports?", turns[2].Text);
        Assert.False(turns[3].IsBuyer);
    }

    [Fact]
    public void Fragments_far_apart_in_different_turns_stay_separate_and_sentences_are_joined()
    {
        var turns = TranscriptCleaner.Clean([U(1, "visitor", "First", "t_1"), U(3, "visitor", "Second", "t_9"),
            U(60, "visitor", "Later.", "t_10")], [], Labels);
        Assert.Equal(["First. Second", "Later."], turns.Select(t => t.Text));
    }

    [Fact]
    public void Repeats_empty_and_system_lines_are_dropped()
    {
        var turns = TranscriptCleaner.Clean([U(1, "visitor", "Hello there.", "t_1"), U(2, "visitor", "hello there.", "t_1"),
            U(3, "system", "noise"), U(4, "agent", "   ")], [], Labels);
        Assert.Equal("Hello there.", Assert.Single(turns).Text);
    }

    [Fact]
    public void Interrupted_agent_replies_are_cut_to_what_was_spoken()
    {
        var turns = TranscriptCleaner.Clean([U(1, "agent", "This report shows revenue by region and rep.", "t_1"),
            U(20, "agent", "Never said.", "t_2"), U(40, "agent", "Short", "t_3")],
            [new Interruption("t_1", 19), new Interruption("t_2", 0), new Interruption("t_3", 99)], Labels);
        Assert.Equal(["This report shows r [interrupted]", "Short"], turns.Select(t => t.Text));
    }

    [Fact]
    public void Buyer_and_participants_get_names_or_defaults()
    {
        var turns = TranscriptCleaner.Clean([U(1, "visitor", "Hi"), U(20, "participant", "Hello", speaker: "Raj"),
            U(40, "participant", "Hey")], [], new SpeakerLabels("Ava", null));
        Assert.Equal(["Buyer", "Raj", "Participant"], turns.Select(t => t.Speaker));
    }

    [Fact]
    public void Long_transcripts_are_cut_in_the_middle()
    {
        var turns = Enumerable.Range(0, 200).Select(i => new TranscriptTurn(PpData.Start.AddSeconds(i * 10), "visitor", "B",
            $"line {i} " + new string('x', 80))).ToList();
        var text = TranscriptCleaner.ToText(turns, 2000);
        Assert.True(text.Length <= 2100);
        Assert.StartsWith("B (buyer): line 0 ", text, StringComparison.Ordinal);
        Assert.Contains("turns omitted", text, StringComparison.Ordinal);
        Assert.Contains("line 199 ", text, StringComparison.Ordinal);
        Assert.Equal("B (buyer): short", TranscriptCleaner.ToText([turns[0] with { Text = "short" }], 2000));
    }

    [Fact]
    public void Artefact_json_is_parsed_and_bad_entries_skipped()
    {
        var json = """
            {"turns":[{"ts":"2026-12-15T10:00:01+00:00","turn_id":"t_1","actor":"visitor","text":"Hi","language":"en","speaker_name":null},
                      {"ts":"not a date","actor":"visitor","text":"x"},{"actor":"agent"},7]}
            """;
        var parsed = TranscriptSource.Parse(Encoding.UTF8.GetBytes(json));
        Assert.NotNull(parsed);
        Assert.Equal("Hi", Assert.Single(parsed).Text);
        Assert.Null(TranscriptSource.Parse("[1]"u8));
        Assert.Null(TranscriptSource.Parse("{oops"u8));
    }

    [Theory]
    [InlineData("tenants/{t}/sessions/{s}/transcript.json", true)]
    [InlineData("tenants/{t}/sessions/{other}/transcript.json", false)]
    [InlineData("tenants/{t}/sessions/{s}/../x", false)]
    [InlineData("other/{t}/sessions/{s}/transcript.json", false)]
    [InlineData("", false)]
    public void Only_refs_under_the_sessions_own_folder_are_read(string pattern, bool expected)
    {
        var t = Guid.CreateVersion7();
        var s = Guid.CreateVersion7();
        var reference = pattern.Replace("{t}", t.ToString(), StringComparison.Ordinal).Replace("{s}", s.ToString(), StringComparison.Ordinal)
            .Replace("{other}", Guid.CreateVersion7().ToString(), StringComparison.Ordinal);
        Assert.Equal(expected, TranscriptSource.IsOwnRef(reference, t, s));
    }

    [Fact]
    public async Task Source_prefers_the_artefact_and_falls_back_to_events()
    {
        var root = Path.Combine(Path.GetTempPath(), "da-pp-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new FileObjectStore(root);
            var source = new TranscriptSource(store, NullLogger<TranscriptSource>.Instance);
            var events = new[] { PpData.Say(1, "visitor", "from events", "t_1"),
                PpData.Event(2, "utterance.interrupted", "agent", new { spoken_chars = 3, total_chars = 9 }, "t_1") };
            var session = PpData.Session(events);
            var key = $"tenants/{session.TenantId}/sessions/{session.SessionId}/transcript.json";

            var (fromEvents, cuts) = await source.LoadAsync(session with { TranscriptRef = key }, default);
            Assert.Equal("from events", Assert.Single(fromEvents).Text);
            Assert.Equal(3, Assert.Single(cuts).SpokenChars);

            await store.PutAsync(key, new MemoryStream(Encoding.UTF8.GetBytes(
                """{"turns":[{"ts":"2026-12-15T10:00:01Z","turn_id":"t_1","actor":"visitor","text":"from artefact"}]}""")),
                "application/json", default);
            var (fromArtefact, _) = await source.LoadAsync(session with { TranscriptRef = key }, default);
            Assert.Equal("from artefact", Assert.Single(fromArtefact).Text);

            await store.PutAsync(key, new MemoryStream("not json"u8.ToArray()), "application/json", default);
            var (malformed, _) = await source.LoadAsync(session with { TranscriptRef = key }, default);
            Assert.Equal("from events", Assert.Single(malformed).Text);

            await store.PutAsync(key, new MemoryStream(new byte[TranscriptSource.MaxTranscriptBytes + 1]), "application/json", default);
            var (tooLarge, _) = await source.LoadAsync(session with { TranscriptRef = key }, default);
            Assert.Equal("from events", Assert.Single(tooLarge).Text);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
