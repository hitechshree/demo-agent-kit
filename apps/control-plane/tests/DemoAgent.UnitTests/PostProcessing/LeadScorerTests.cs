extern alias postprocessing;

using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Security;
using postprocessing::DemoAgent.PostProcessing.Scoring;

namespace DemoAgent.UnitTests.PostProcessing;

public sealed class LeadScorerTests
{
    private static LeadSignals Signals(Dictionary<string, string?>? qualification = null, int turns = 6, int duration = 420,
        bool booked = false, bool pricing = false) =>
        new(PpData.Fields, qualification ?? [], turns, duration, booked, pricing);

    [Fact]
    public void Engaged_buyer_with_timeline_pricing_and_booking_is_hot()
    {
        var result = LeadScorer.Score(Signals(new() { ["role"] = "VP Sales", ["team_size"] = "25", ["timeline"] = "this quarter" },
            turns: 12, duration: 900, booked: true, pricing: true));
        // 25 qualification + 20 timeline + 15 pricing + 25 booking + 15 turns + 10 duration
        Assert.Equal(110, result.Points);
        Assert.Equal(LeadScore.Hot, result.Band);
        Assert.Equal(["Booked a follow-up call", "Timeline within 3 months", "Asked about pricing or contract",
            "3 of 5 qualification questions answered"], result.Reasons);
    }

    [Fact]
    public void Many_points_without_a_buying_signal_stay_warm()
    {
        var result = LeadScorer.Score(Signals(new()
        {
            ["role"] = "VP", ["team_size"] = "25", ["current_tool"] = "Zoho", ["timeline"] = "next year", ["budget_authority"] = "me",
        }, turns: 15, duration: 1200));
        Assert.Equal(55, result.Points);
        Assert.Equal(LeadScore.Warm, result.Band);
        Assert.Contains("15 buyer turns in 20 min", result.Reasons);
    }

    [Fact]
    public void Placeholder_answers_do_not_count_and_a_silent_buyer_is_cold()
    {
        var capped = LeadScorer.Score(Signals(new()
        {
            ["role"] = "a", ["team_size"] = "b", ["current_tool"] = "c", ["timeline"] = "unknown", ["budget_authority"] = "null",
        }, turns: 0, duration: 0));
        Assert.Equal(25, capped.Points);
        Assert.Equal(LeadScore.Cold, capped.Band);
    }

    [Theory]
    [InlineData(1, 0, 0, LeadScore.Cold)]
    [InlineData(3, 300, 10, LeadScore.Cold)]
    [InlineData(10, 600, 25, LeadScore.Cold)]
    public void Engagement_alone_scores_low(int turns, int duration, int points, LeadScore band)
    {
        var result = LeadScorer.Score(Signals(turns: turns, duration: duration));
        Assert.Equal((points, band), (result.Points, result.Band));
    }

    [Theory]
    [InlineData("ASAP", true)]
    [InlineData("this quarter", true)]
    [InlineData("next month", true)]
    [InlineData("in 6 weeks", true)]
    [InlineData("within 2 months", true)]
    [InlineData("three months", true)]
    [InlineData("60 days", true)]
    [InlineData("in 6 months", false)]
    [InlineData("20 weeks", false)]
    [InlineData("next year", false)]
    [InlineData("not sure", false)]
    public void Near_term_timelines_are_recognised(string timeline, bool expected) =>
        Assert.Equal(expected, LeadScorer.IsNearTerm(timeline));

    [Theory]
    [InlineData("What is the pricing for 25 seats?", true)]
    [InlineData("How much does it cost", true)]
    [InlineData("Can we sign an annual contract?", true)]
    [InlineData("Can I export to Excel?", false)]
    public void Pricing_questions_are_recognised(string text, bool expected) => Assert.Equal(expected, LeadScorer.MentionsPricing(text));

    [Fact]
    public void Model_reasons_are_kept_only_when_the_model_agrees_and_disqualified_wins()
    {
        var formula = new LeadScoreResult(70, LeadScore.Hot, ["formula"]);
        AssertCombined(LeadScorer.Combine(formula, LeadScore.Hot, ["model", " "]), LeadScore.Hot, "model");
        AssertCombined(LeadScorer.Combine(formula, LeadScore.Warm, ["model"]), LeadScore.Hot, "formula");
        AssertCombined(LeadScorer.Combine(formula, null, null), LeadScore.Hot, "formula");
        Assert.Equal(LeadScore.Disqualified, LeadScorer.Combine(formula, LeadScore.Disqualified, ["Student project"]).Score);
        Assert.Single(LeadScorer.Combine(formula, LeadScore.Disqualified, []).Reasons);
    }

    private static void AssertCombined((LeadScore Score, IReadOnlyList<string> Reasons) actual, LeadScore score, string reason)
    {
        Assert.Equal(score, actual.Score);
        Assert.Equal(reason, Assert.Single(actual.Reasons));
    }

    [Theory]
    [InlineData("jane@acme.com", "j***@acme.com")]
    [InlineData("  x@y.io ", "x***@y.io")]
    [InlineData("not-an-email", "***")]
    [InlineData(null, null)]
    public void Emails_are_masked(string? email, string? expected) => Assert.Equal(expected, PiiMask.Email(email));

    [Fact]
    public void Phones_and_free_text_are_masked()
    {
        Assert.Equal("**********10", PiiMask.Phone("+91 98765 43210"));
        Assert.Equal("*", PiiMask.Phone("7"));
        Assert.Null(PiiMask.Phone(" "));
        Assert.Equal("Mail p***@acme.com or call **********10 on 2026-12-18 for 25 seats.",
            PiiMask.Text("Mail priya@acme.com or call +91 98765 43210 on 2026-12-18 for 25 seats."));
    }
}
