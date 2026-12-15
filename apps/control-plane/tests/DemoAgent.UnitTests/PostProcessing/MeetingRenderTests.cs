extern alias postprocessing;

using System.Text.Json;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Messaging;
using postprocessing::DemoAgent.PostProcessing.Delivery;

namespace DemoAgent.UnitTests.PostProcessing;

/// <summary>Email and Slack rendering of meeting briefs; the HTML is compared to a committed snapshot.</summary>
public sealed class MeetingRenderTests
{
    private const string SnapshotName = "meeting-brief-email.html";
    private static readonly string[] PriyaQuestions = ["What is the pricing for 25 seats?", "Does it work with <!channel> HubSpot?"];

    internal static Brief MeetingBrief(string outcome = "completed", double? inCall = 754) =>
        MessageJson.Deserialize<Brief>(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?>
        {
            ["brief_id"] = "0193c700-0000-7000-8000-000000000001", ["session_id"] = "0193c6f2-0000-7000-8000-000000000001",
            ["generated_at"] = PpData.Start,
            ["buyer"] = new Dictionary<string, object?>
            {
                ["name"] = "Priya Shah", ["email_masked"] = null, ["company"] = "Acme <Logistics>", ["role"] = null,
                ["participants"] = new object[]
                {
                    new { name = "Rahul Rep", email_masked = "r***@seller.test", is_host = true, talk_time_s = 95, turns = 4, questions = Array.Empty<string>() },
                    new { name = "Priya <b>Shah</b>", email_masked = "p***@acme.com", is_host = false, talk_time_s = 200, turns = 1,
                        questions = PriyaQuestions },
                    new { name = "Guest 7", email_masked = (string?)null, is_host = false, talk_time_s = 12.4, turns = 2, questions = Array.Empty<string>() },
                },
            },
            ["summary"] = "The team reviewed sales reports and asked about pricing.", ["use_case"] = "Sales reporting for 25 reps.",
            ["lead_score"] = "warm", ["lead_score_reasons"] = new List<string> { "Asked about pricing" },
            ["questions"] = new[] { new { text = "What is the pricing for 25 seats?", answered = false } },
            ["language"] = "en",
            ["meeting"] = new { platform = "zoom", outcome, admitted = inCall is not null, in_call_s = inCall },
            ["links"] = new { console = "https://console.test/sessions/0193c6f2-0000-7000-8000-000000000001", recording = (string?)null, transcript = (string?)null },
        }))!;

    [Fact]
    public void Meeting_email_matches_the_snapshot()
    {
        var html = BriefRenderer.Email(MeetingBrief(), "Fixture CRM", ["sales@acme.test"]).Html.Replace("\r\n", "\n", StringComparison.Ordinal);
        var path = Path.Combine(SourceDir(), "Snapshots", SnapshotName);
        if (Environment.GetEnvironmentVariable("UPDATE_SNAPSHOTS") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, html);
        }

        Assert.True(File.Exists(path), $"Snapshot {SnapshotName} missing: run the test with UPDATE_SNAPSHOTS=1 and review it.");
        Assert.Equal(File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal), html);
    }

    [Fact]
    public void Meeting_email_shows_participants_encoded_with_masked_emails()
    {
        var mail = BriefRenderer.Email(MeetingBrief(), "Fixture CRM", ["sales@acme.test"]);
        Assert.Contains("Meeting: Zoom, Completed, 12 min 34 s in the call", mail.Html, StringComparison.Ordinal);
        Assert.Contains("Rahul Rep (host) - 1 min 35 s talk time, 4 turns, r***@seller.test", mail.Html, StringComparison.Ordinal);
        Assert.Contains("Priya &lt;b&gt;Shah&lt;/b&gt; - 3 min 20 s talk time, 1 turn, p***@acme.com", mail.Html, StringComparison.Ordinal);
        Assert.Contains("Guest 7 - 12 s talk time, 2 turns</li>", mail.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("<b>Shah", mail.Html, StringComparison.Ordinal);
        Assert.Contains("- Priya <b>Shah</b> - 3 min 20 s talk time, 1 turn, p***@acme.com\n    asked: What is the pricing for 25 seats?",
            mail.Text, StringComparison.Ordinal);
        Assert.Contains("Meeting: Zoom, Completed", mail.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("waiting_room_timeout", "Meeting: Zoom, Waiting room timeout (not admitted)")]
    [InlineData("removed_by_host", "Meeting: Zoom, Removed by the host")]
    [InlineData("not_admitted", "Meeting: Zoom, Not admitted")]
    [InlineData("bot_failed", "Meeting: Zoom, Agent could not join")]
    public void Outcomes_are_named(string outcome, string expected)
    {
        var mail = BriefRenderer.Email(MeetingBrief(outcome, null), "Fixture CRM", ["sales@acme.test"]);
        Assert.Contains(expected + "</p>", mail.Html, StringComparison.Ordinal);
    }

    [Fact]
    public void Slack_lists_participants_escaped()
    {
        var text = JsonDocument.Parse(BriefRenderer.Slack(MeetingBrief(), "Fixture CRM")).RootElement.GetProperty("text").GetString()!;
        Assert.Contains("\nMeeting: Zoom, Completed, 12 min 34 s in the call\n", text, StringComparison.Ordinal);
        Assert.Contains("*Participants:*", text, StringComparison.Ordinal);
        Assert.Contains("• Priya &lt;b&gt;Shah&lt;/b&gt; - 3 min 20 s talk time, 1 turn, p***@acme.com - asked: What is the pricing for 25 seats? | Does it work with &lt;!channel&gt; HubSpot?",
            text, StringComparison.Ordinal);
        Assert.DoesNotContain("<!channel>", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Widget_briefs_render_without_meeting_parts()
    {
        var mail = BriefRenderer.Email(DeliveryTests.SampleBrief(), "Fixture CRM", ["sales@acme.test"]);
        Assert.DoesNotContain("Participants", mail.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("Meeting:", mail.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("{{", mail.Html, StringComparison.Ordinal);
    }

    private static string SourceDir([System.Runtime.CompilerServices.CallerFilePath] string file = "") =>
        Path.GetDirectoryName(file) ?? throw new InvalidOperationException("no source path");
}
