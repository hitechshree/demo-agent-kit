extern alias postprocessing;

using DemoAgent.Shared.Metering;
using Microsoft.Extensions.Logging.Abstractions;
using DemoAgent.UnitTests.Orchestrator;
using postprocessing::DemoAgent.PostProcessing;
using postprocessing::DemoAgent.PostProcessing.Metering;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace DemoAgent.UnitTests.PostProcessing;

public sealed class UsageMeterTests
{
    private static readonly Guid Tenant = Guid.CreateVersion7();
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    internal static UsageMeter Meter(FakeUsageStore store, FakeEmailSender email, TimeProvider? clock = null) =>
        new(store, email, new PlanAllowances("starter=100"), DeliveryTests.Metrics(),
            MsOptions.Create(new PostProcessingOptions { AdminConsoleUrl = "https://console.test" }), clock ?? new ManualClock { Now = Now },
            NullLogger<UsageMeter>.Instance);

    private static Guid Ended(FakeUsageStore store, int minutes)
    {
        var id = Guid.CreateVersion7();
        store.EndedSessions[id] = minutes;
        return id;
    }

    [Fact]
    public async Task A_session_is_metered_once_and_below_80_percent_nothing_is_sent()
    {
        var store = new FakeUsageStore();
        var email = new FakeEmailSender();
        var meter = Meter(store, email);
        var id = Ended(store, 10);

        Assert.Equal(MeterOutcome.Metered, (await meter.MeterAsync(Tenant, id, default)).Outcome);
        Assert.Equal(MeterOutcome.AlreadyMetered, (await meter.MeterAsync(Tenant, id, default)).Outcome);

        Assert.Equal(10m, store.Month.Minutes);
        Assert.Empty(email.Sent);
    }

    [Fact]
    public async Task The_80_and_100_percent_alerts_are_sent_once_each()
    {
        var store = new FakeUsageStore();
        var email = new FakeEmailSender();
        var meter = Meter(store, email);

        await meter.MeterAsync(Tenant, Ended(store, 80), default);
        await meter.MeterAsync(Tenant, Ended(store, 5), default);
        await meter.MeterAsync(Tenant, Ended(store, 20), default);
        await meter.MeterAsync(Tenant, Ended(store, 20), default);

        Assert.Equal(2, email.Sent.Count);
        Assert.Contains("80% of monthly demo minutes", email.Sent[0].Subject, StringComparison.Ordinal);
        Assert.Contains("used up", email.Sent[1].Subject, StringComparison.Ordinal);
        Assert.Equal(["owner@acme.test"], email.Sent[1].To);
        Assert.Contains("used 105 of 100 demo minutes (105%)", email.Sent[1].Text, StringComparison.Ordinal);
        Assert.Contains("https://console.test/", email.Sent[1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Jumping_past_100_percent_sends_only_the_100_percent_alert_and_marks_both()
    {
        var store = new FakeUsageStore { Month = new FakeUsageStore().Month with { HardStop = true, TenantName = "<Acme>" } };
        var email = new FakeEmailSender();

        await Meter(store, email).MeterAsync(Tenant, Ended(store, 150), default);

        var mail = Assert.Single(email.Sent);
        Assert.Contains("hard stop is on", mail.Text, StringComparison.Ordinal);
        Assert.Contains("&lt;Acme&gt;", mail.Html, StringComparison.Ordinal);
        Assert.NotNull(store.Month.Alert80SentAt);
        Assert.NotNull(store.Month.Alert100SentAt);
    }

    [Fact]
    public async Task A_failed_send_releases_the_claim_without_failing_and_the_next_session_retries()
    {
        var store = new FakeUsageStore();
        var email = new FakeEmailSender { Fail = true };
        var meter = Meter(store, email);

        await meter.MeterAsync(Tenant, Ended(store, 85), default);
        Assert.Equal([UsageAlertLevel.Warning], store.Released);
        Assert.Null(store.Month.Alert80SentAt);

        email.Fail = false;
        await meter.MeterAsync(Tenant, Ended(store, 1), default);
        Assert.Single(email.Sent);
        Assert.NotNull(store.Month.Alert80SentAt);
    }

    [Fact]
    public async Task Without_email_or_recipients_the_alert_is_still_marked_for_the_banner()
    {
        var store = new FakeUsageStore();
        await Meter(store, new FakeEmailSender(enabled: false)).MeterAsync(Tenant, Ended(store, 90), default);
        Assert.NotNull(store.Month.Alert80SentAt);

        var other = new FakeUsageStore();
        other.Recipients.Clear();
        var email = new FakeEmailSender();
        await Meter(other, email).MeterAsync(Tenant, Ended(other, 100), default);
        Assert.Empty(email.Sent);
        Assert.NotNull(other.Month.Alert100SentAt);
    }

    [Fact]
    public async Task Unended_sessions_and_past_months_send_no_alert()
    {
        var store = new FakeUsageStore();
        var email = new FakeEmailSender();
        Assert.Equal(MeterOutcome.NotEnded, (await Meter(store, email).MeterAsync(Tenant, Guid.CreateVersion7(), default)).Outcome);

        var january = new ManualClock { Now = new DateTimeOffset(2027, 1, 2, 0, 0, 0, TimeSpan.Zero) };
        var result = await Meter(store, email, january).MeterAsync(Tenant, Ended(store, 100), default);
        Assert.Equal(MeterOutcome.Metered, result.Outcome);
        Assert.Empty(email.Sent);
        Assert.Null(store.Month.Alert100SentAt);
    }

    [Fact]
    public async Task The_tenant_allowance_override_wins_over_the_plan()
    {
        var store = new FakeUsageStore { Month = new FakeUsageStore().Month with { AllowanceOverride = 1000 } };
        var email = new FakeEmailSender();
        await Meter(store, email).MeterAsync(Tenant, Ended(store, 100), default);
        Assert.Empty(email.Sent);
    }
}
