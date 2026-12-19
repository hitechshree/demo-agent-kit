using DemoAgent.Core.Api.Endpoints;

namespace DemoAgent.UnitTests.Api;

public sealed class OnboardingBuilderTests
{
    private static readonly DateTimeOffset Created = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    private static OnboardingFacts Fresh(string loginMethod = "password") => new(
        Guid.CreateVersion7(), Created, loginMethod, false, null, null, null, 0, 0, 0, null, 0, null);

    [Fact]
    public void New_app_has_only_the_app_step_done_and_counts_elapsed_time()
    {
        var status = OnboardingBuilder.Build(Fresh(), Created.AddHours(3));

        Assert.Equal(1, status.CompletedSteps);
        Assert.Equal(6, status.TotalSteps);
        Assert.Equal(["app", "credentials", "map", "persona", "knowledge", "widget"], status.Steps.Select(s => s.Key));
        Assert.Null(status.LiveAt);
        Assert.Null(status.TimeToLiveS);
        Assert.Equal(3 * 3600, status.ElapsedS);
        Assert.Contains("No allowed widget origin", status.Steps[5].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Completed_onboarding_reports_time_to_live_from_first_publish()
    {
        var published = Created.AddHours(5);
        var facts = Fresh() with
        {
            HasCredentials = true, CredentialsSetAt = Created.AddMinutes(10), FirstPublishedAt = published,
            FirstPersonaAt = Created.AddMinutes(1), PersonaCount = 2, ReadyKnowledgeSources = 1, KnowledgeSources = 3,
            FirstKnowledgeReadyAt = Created.AddHours(1), WidgetOrigins = 1, FirstWidgetSessionAt = Created.AddHours(6),
        };

        var status = OnboardingBuilder.Build(facts, Created.AddDays(2));

        Assert.Equal(6, status.CompletedSteps);
        Assert.Equal(published, status.LiveAt);
        Assert.Equal(5 * 3600, status.TimeToLiveS);
        Assert.Equal(5 * 3600, status.ElapsedS);
        Assert.Equal("1 of 3 knowledge source(s) ready.", status.Steps[4].Detail);
        Assert.Equal("The widget started a session.", status.Steps[5].Detail);
    }

    [Fact]
    public void App_without_sign_in_needs_no_credentials_and_origins_alone_do_not_complete_the_widget()
    {
        var status = OnboardingBuilder.Build(Fresh("none") with { WidgetOrigins = 2 }, Created);

        Assert.True(status.Steps[1].Done);
        Assert.Equal(Created, status.Steps[1].DoneAt);
        Assert.False(status.Steps[5].Done);
        Assert.Contains("2 allowed origin(s)", status.Steps[5].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Clock_skew_never_gives_negative_durations()
    {
        var status = OnboardingBuilder.Build(Fresh(), Created.AddMinutes(-5));
        Assert.Equal(0, status.ElapsedS);
    }
}
