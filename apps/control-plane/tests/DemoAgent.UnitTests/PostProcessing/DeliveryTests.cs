extern alias postprocessing;
using DemoAgent.Shared.Email;

using System.Diagnostics.Metrics;
using System.Net;
using System.Text.Json;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using postprocessing::DemoAgent.PostProcessing;
using postprocessing::DemoAgent.PostProcessing.Delivery;
using postprocessing::DemoAgent.PostProcessing.Sessions;

namespace DemoAgent.UnitTests.PostProcessing;

public sealed class DeliveryTests
{
    internal static Brief SampleBrief(string summary = "Priya reviewed <reports> & asked <!channel> about pricing.") =>
        MessageJson.Deserialize<Brief>(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?>
        {
            ["brief_id"] = Guid.CreateVersion7(), ["session_id"] = Guid.CreateVersion7(), ["generated_at"] = PpData.Start,
            ["buyer"] = new { name = "Priya <S>", email_masked = "p***@acme.com", company = "Acme", role = "Head of Sales Ops" },
            ["summary"] = summary, ["use_case"] = "Sales reporting.", ["lead_score"] = "hot",
            ["lead_score_reasons"] = new List<string> { "Timeline within 3 months" },
            ["questions"] = new[] { new { text = "Can I export to Excel?", answered = true } },
            ["qualification"] = new Dictionary<string, string?> { ["team_size"] = "25", ["timeline"] = null },
            ["features_viewed"] = new[] { new { feature = "Sales reports", seconds = 140.4 } },
            ["next_step"] = "Technical call", ["open_questions"] = new List<string> { "SAML" }, ["language"] = "en",
            ["links"] = new { console = "https://console.test/sessions/1", recording = (string?)null, transcript = "javascript:alert(1)" },
        }))!;

    internal static PostProcessingMetrics Metrics() =>
        new(new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>());

    [Fact]
    public void Email_is_html_encoded_with_a_plain_text_alternative()
    {
        var mail = BriefRenderer.Email(SampleBrief(), "Fixture CRM", ["sales@acme.test"]);
        Assert.Equal("[HOT] AI demo brief: Priya <S> (Acme)", mail.Subject);
        Assert.Contains("Priya &lt;S&gt; (Acme)", mail.Html, StringComparison.Ordinal);
        Assert.Contains("&lt;reports&gt; &amp; asked", mail.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("<reports>", mail.Html, StringComparison.Ordinal);
        Assert.Contains("Sales reports (140 s)", mail.Html, StringComparison.Ordinal);
        Assert.Contains("href=\"https://console.test/sessions/1\"", mail.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("{{", mail.Html, StringComparison.Ordinal);
        Assert.Contains("Lead score: hot", mail.Text, StringComparison.Ordinal);
        Assert.Contains("- team_size: 25", mail.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("timeline", mail.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Slack_text_escapes_control_characters()
    {
        var text = JsonDocument.Parse(BriefRenderer.Slack(SampleBrief(), "Fixture CRM")).RootElement.GetProperty("text").GetString()!;
        Assert.StartsWith("*HOT lead* from an AI demo of Fixture CRM: *Priya &lt;S&gt; (Acme)*", text, StringComparison.Ordinal);
        Assert.Contains("&lt;!channel&gt;", text, StringComparison.Ordinal);
        Assert.DoesNotContain("<!channel>", text, StringComparison.Ordinal);
        Assert.Contains("• Can I export to Excel?", text, StringComparison.Ordinal);
        Assert.EndsWith("<https://console.test/sessions/1|Open in console>", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Delivery_sends_one_email_and_posts_each_slack_webhook()
    {
        var (delivery, email, slack, secrets) = Delivery();
        secrets.Values["tenant/x/slack"] = new Dictionary<string, string> { ["webhook_url"] = "https://hooks.slack.com/services/T/B/x" };
        secrets.Values["tenant/x/bad"] = new Dictionary<string, string> { ["webhook_url"] = "http://169.254.169.254/latest" };
        var outcome = await delivery.DeliverAsync(SampleBrief(), "Fixture CRM",
            new DeliveryTargets(["a@acme.test", "b@acme.test"], ["tenant/x/slack", "tenant/x/bad", "tenant/x/missing"], []), default);

        Assert.Equal(new DeliveryOutcome(1, 0, 1, 2), outcome);
        Assert.Equal(["a@acme.test", "b@acme.test"], Assert.Single(email.Sent).To);
        Assert.Equal("https://hooks.slack.com/services/T/B/x", Assert.Single(slack.Posted).Url);
    }

    [Fact]
    public async Task Email_failures_and_missing_smtp_do_not_throw()
    {
        var (delivery, email, _, _) = Delivery();
        email.Fail = true;
        Assert.Equal(new DeliveryOutcome(0, 1, 0, 0),
            await delivery.DeliverAsync(SampleBrief(), "App", new DeliveryTargets(["a@acme.test"], [], []), default));

        var (disabled, disabledEmail, _, _) = Delivery(emailEnabled: false);
        Assert.Equal(new DeliveryOutcome(0, 0, 0, 0),
            await disabled.DeliverAsync(SampleBrief(), "App", new DeliveryTargets(["a@acme.test"], [], []), default));
        Assert.Empty(disabledEmail.Sent);
        Assert.Equal(new DeliveryOutcome(0, 0, 0, 0), await disabled.DeliverAsync(SampleBrief(), "App", DeliveryTargets.None, default));
    }

    [Theory]
    [InlineData("https://hooks.slack.com/services/T/B/x", true)]
    [InlineData("HTTPS://HOOKS.SLACK.COM/services/x", true)]
    [InlineData("http://hooks.slack.com/services/x", false)]
    [InlineData("https://hooks.slack.com:8443/services/x", false)]
    [InlineData("https://user:pw@hooks.slack.com/services/x", false)]
    [InlineData("https://hooks.slack.com.evil.test/x", false)]
    [InlineData("https://127.0.0.1/x", false)]
    [InlineData("not a url", false)]
    public void Slack_webhooks_are_limited_to_allowed_https_hosts(string url, bool ok)
    {
        if (ok)
        {
            Assert.Equal("hooks.slack.com", SlackWebhookNotifier.Validate(url, ["hooks.slack.com"]).Host);
        }
        else
        {
            Assert.Throws<ArgumentException>(() => SlackWebhookNotifier.Validate(url, ["hooks.slack.com"]));
        }
    }

    [Fact]
    public async Task Slack_notifier_posts_json_and_reports_errors()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK);
        var notifier = new SlackWebhookNotifier(new HttpClient(handler), ["hooks.slack.com"]);
        await notifier.PostAsync("https://hooks.slack.com/services/x", "{\"text\":\"hi\"}", default);
        Assert.Equal("{\"text\":\"hi\"}", handler.Bodies.Single());
        Assert.Equal("application/json", handler.ContentTypes.Single());

        var failing = new SlackWebhookNotifier(new HttpClient(new RecordingHandler(HttpStatusCode.Forbidden)), ["hooks.slack.com"]);
        await Assert.ThrowsAsync<HttpRequestException>(() => failing.PostAsync("https://hooks.slack.com/services/x", "{}", default));
        await Assert.ThrowsAsync<ArgumentException>(() => failing.PostAsync("https://evil.test/x", "{}", default));
    }

    [Fact]
    public async Task Smtp_sender_parses_its_url_and_is_disabled_without_one()
    {
        Assert.False(new SmtpEmailSender(null, "Demo <b@demo.test>").Enabled);
        Assert.True(new SmtpEmailSender("smtp://mailpit:1025", "b@demo.test").Enabled);
        Assert.True(new SmtpEmailSender("smtps://user:p%40ss@relay.test:587", "b@demo.test").Enabled);
        Assert.Throws<InvalidOperationException>(() => new SmtpEmailSender("http://mailpit", "b@demo.test"));
        Assert.Throws<InvalidOperationException>(() => new SmtpEmailSender("smtp:/", "b@demo.test"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new SmtpEmailSender("", "b@demo.test")
            .SendAsync(new EmailMessage(["a@acme.test"], "s", "<p>h</p>", "t"), default));
    }

    [Fact]
    public async Task Smtp_sender_reports_an_unreachable_server()
    {
        // Port 9 on loopback: nothing listens, the connection is refused at once. No real mail is ever sent.
        var sender = new SmtpEmailSender("smtp://127.0.0.1:9", "b@demo.test");
        await Assert.ThrowsAnyAsync<Exception>(() => sender.SendAsync(new EmailMessage(["a@acme.test"], "s", "<p>h</p>", "t"), default));
    }

    private static (BriefDelivery, FakeEmailSender, FakeSlackNotifier, MemorySecretStore) Delivery(bool emailEnabled = true)
    {
        var email = new FakeEmailSender(emailEnabled);
        var slack = new FakeSlackNotifier();
        var secrets = new MemorySecretStore();
        return (new BriefDelivery(email, slack, secrets, Metrics(), NullLogger<BriefDelivery>.Instance), email, slack, secrets);
    }
}

internal sealed class RecordingHandler(HttpStatusCode status, string body = "{}") : HttpMessageHandler
{
    public List<string> Bodies { get; } = [];

    public List<string?> ContentTypes { get; } = [];

    public List<HttpRequestMessage> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
        ContentTypes.Add(request.Content?.Headers.ContentType?.MediaType);
        return new HttpResponseMessage(status) { Content = new StringContent(body) };
    }
}
