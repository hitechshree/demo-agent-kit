extern alias postprocessing;

using DemoAgent.Shared.Contracts;
using postprocessing::DemoAgent.PostProcessing.Meetings;
using postprocessing::DemoAgent.PostProcessing.Transcripts;

namespace DemoAgent.UnitTests.PostProcessing;

public sealed class MeetingStatsTests
{
    private static RawUtterance Say(int second, string text, string? speaker, string? participantId = null, int? durationMs = null,
        string actor = "participant") =>
        new(PpData.Start.AddSeconds(second), null, actor, text, "en", speaker, participantId, durationMs);

    [Theory]
    [InlineData("What does it cost for 40 seats?", true)]
    [InlineData("Ava, can you show the sales report", true)]
    [InlineData("so how do exports work", true)]
    [InlineData("Show me the sales report.", false)]
    [InlineData("Can you show me that.", false)]
    [InlineData("We use Zoho today", false)]
    [InlineData("Right?", false)]
    [InlineData("you know?", false)]
    [InlineData("Can you hear me?", false)]
    [InlineData("How much?", true)]
    [InlineData("क्या यह हिंदी में काम करता है?", true)]
    public void Question_heuristic(string sentence, bool expected) =>
        Assert.Equal(expected, QuestionDetector.IsQuestion(sentence, "Ava"));

    [Fact]
    public void Questions_are_split_by_sentence_masked_and_capped()
    {
        var text = "Nice. Can I export to Excel? Also mail me at john.doe@acme.com, okay? " + new string('w', 400) + " ok?";
        var questions = QuestionDetector.Questions(text, "Ava").ToList();
        Assert.Equal("Can I export to Excel?", questions[0]);
        Assert.Contains("j***@acme.com", questions[1], StringComparison.Ordinal);
        Assert.DoesNotContain("john.doe", string.Concat(questions), StringComparison.Ordinal);
        Assert.All(questions, q => Assert.True(q.Length <= QuestionDetector.MaxQuestionChars));
    }

    [Fact]
    public void Participants_are_matched_by_id_then_name_and_talk_time_prefers_the_provider()
    {
        MeetingParticipantRow[] rows =
        [
            new("p-1", "Priya Shah", "priya.shah@acme.com", false, 0),
            new("p-2", "Rahul (Seller)", "rahul@seller.test", true, 95),
            new("p-bot", "Ava", null, false, 0),
        ];
        RawUtterance[] utterances =
        [
            Say(1, "Hi everyone, Ava will show the product.", "Rahul (Seller)", "p-2"),
            Say(5, "Can I export to Excel?", "Priya", "p-1", 2000),
            Say(9, "And what about SSO", "priya shah", null, 3000),
            Say(12, "Can I export to Excel?", "Priya", "p-1", 1500),
            Say(14, "Hello, does this work with HubSpot?", "Guest 7"),
            Say(20, "I'll answer that.", "Ava", actor: "agent"),
            Say(22, "   ", "Guest 7"),
        ];

        var stats = ParticipantStats.Build(rows, utterances, "Ava", "Ava");

        Assert.Equal(["Rahul (Seller)", "Priya Shah", "Guest 7"], stats.Select(p => p.Name));
        var rahul = stats[0];
        Assert.Equal((95, true, 1, "r***@seller.test"), (rahul.TalkTimeSeconds, rahul.IsHost, rahul.Turns, rahul.EmailMasked));
        Assert.Empty(rahul.Questions);
        var priya = stats[1];
        Assert.Equal((7, 3, "p***@acme.com"), (priya.TalkTimeSeconds, priya.Turns, priya.EmailMasked));
        Assert.Equal(["Can I export to Excel?", "And what about SSO"], priya.Questions);
        var guest = stats[2];
        Assert.Equal((null, false, 1), (guest.EmailMasked, guest.IsHost, guest.Turns));
        Assert.Equal(2, guest.TalkTimeSeconds);
        Assert.Equal(["Hello, does this work with HubSpot?"], guest.Questions);
    }

    [Fact]
    public void Same_name_with_different_ids_stays_two_people_and_unnamed_speakers_share_one_entry()
    {
        RawUtterance[] utterances =
        [
            Say(1, "What is this?", "Alex", "a-1"), Say(2, "Who is that?", "Alex", "a-2"),
            Say(3, "one two three four five", null), Say(4, "six seven eight nine ten", ""),
            Say(5, "Is there an API?", "Buyer", actor: "visitor"),
        ];
        var stats = ParticipantStats.Build([], utterances, "Ava", null);
        Assert.Equal(2, stats.Count(p => p.Name == "Alex"));
        var unknown = Assert.Single(stats, p => p.Name == "Participant");
        Assert.Equal((2, 4), (unknown.Turns, unknown.TalkTimeSeconds));
        Assert.Contains(stats, p => p.Name == "Buyer" && p.Questions.SequenceEqual(["Is there an API?"]));
        Assert.Equal(2, ParticipantStats.EstimateSeconds("one two three four five"));
    }

    [Fact]
    public void A_silent_participant_row_is_kept_and_the_list_is_capped()
    {
        var rows = Enumerable.Range(0, 60).Select(i => new MeetingParticipantRow($"id-{i}", $"Person {i:D2}", null, false, i)).ToList();
        var stats = ParticipantStats.Build(rows, [], "Ava", "Ava Bot");
        Assert.Equal(ParticipantStats.MaxParticipants, stats.Count);
        Assert.Equal("Person 59", stats[0].Name);
        Assert.All(stats, p => Assert.Equal(0, p.Turns));
    }

    [Theory]
    [InlineData("left", "waiting_room_timeout", false, null, "waiting_room_timeout")]
    [InlineData("left", "timeout_exceeded_waiting_room", false, null, "waiting_room_timeout")]
    [InlineData("left", "bot_kicked_from_call", true, null, "removed_by_host")]
    [InlineData("left", "bot_kicked_from_waiting_room", false, null, "removed_by_host")]
    [InlineData("left", "meeting_ended", true, EndReason.Removed_from_meeting, "removed_by_host")]
    [InlineData("failed", "provider_error", false, null, "bot_failed")]
    [InlineData("left", "meeting_ended", false, null, "not_admitted")]
    [InlineData("left", "api_leave", true, EndReason.Buyer_done, "completed")]
    [InlineData(null, null, false, null, "completed")]
    public void Outcome_comes_from_the_bot_row(string? status, string? reason, bool admitted, EndReason? endReason, string expected)
    {
        var facts = new MeetingFacts("zoom", "Ava", status, reason, admitted ? PpData.Start : null, PpData.Start.AddMinutes(5), []);
        Assert.Equal(expected, MeetingOutcomes.Classify(facts, endReason));
    }

    [Fact]
    public void Synthesised_end_reasons_follow_the_outcome()
    {
        Assert.Equal(EndReason.Removed_from_meeting, MeetingOutcomes.EndReasonFor(MeetingOutcomes.RemovedByHost));
        Assert.Equal(EndReason.Worker_error, MeetingOutcomes.EndReasonFor(MeetingOutcomes.BotFailed));
        Assert.Equal(EndReason.Meeting_ended, MeetingOutcomes.EndReasonFor(MeetingOutcomes.WaitingRoomTimeout));
    }
}
