using DemoAgent.Shared.Metering;

namespace DemoAgent.UnitTests.Metering;

public sealed class UsageMathTests
{
    [Theory]
    [InlineData(null, 0)]
    [InlineData(0, 0)]
    [InlineData(-5, 0)]
    [InlineData(1, 1)]
    [InlineData(60, 1)]
    [InlineData(61, 2)]
    [InlineData(899, 15)]
    public void Billed_minutes_round_the_duration_up(int? seconds, int minutes) =>
        Assert.Equal(minutes, UsageMath.BilledMinutes(seconds));

    [Theory]
    [InlineData(0, 300, 0, UsageAlertLevel.None)]
    [InlineData(239, 300, 79, UsageAlertLevel.None)]
    [InlineData(240, 300, 80, UsageAlertLevel.Warning)]
    [InlineData(299.99, 300, 99, UsageAlertLevel.Warning)]
    [InlineData(300, 300, 100, UsageAlertLevel.Reached)]
    [InlineData(450, 300, 150, UsageAlertLevel.Reached)]
    [InlineData(0, 0, 100, UsageAlertLevel.Reached)]
    public void Percent_and_level_follow_the_80_and_100_thresholds(double used, int allowance, int percent, UsageAlertLevel level)
    {
        Assert.Equal(percent, UsageMath.Percent((decimal)used, allowance));
        Assert.Equal(level, UsageMath.Level((decimal)used, allowance));
    }

    [Fact]
    public void The_month_is_the_utc_month()
    {
        Assert.Equal(new DateOnly(2026, 12, 1), UsageMath.MonthOf(new DateTimeOffset(2026, 12, 31, 23, 59, 0, TimeSpan.Zero)));
        // 1 Jan 03:00 in India is still 31 Dec in UTC.
        Assert.Equal(new DateOnly(2026, 12, 1), UsageMath.MonthOf(new DateTimeOffset(2027, 1, 1, 3, 0, 0, TimeSpan.FromHours(5.5))));
    }

    [Fact]
    public void Exhausted_and_wire_names()
    {
        Assert.True(UsageMath.IsExhausted(300, 300));
        Assert.False(UsageMath.IsExhausted(299.5m, 300));
        Assert.Equal(["none", "warning", "reached"],
            new[] { UsageAlertLevel.None, UsageAlertLevel.Warning, UsageAlertLevel.Reached }.Select(UsageMath.Wire));
    }

    [Fact]
    public void Plan_allowances_have_defaults_overrides_and_tenant_values()
    {
        var plans = new PlanAllowances(null);
        Assert.Equal((300, 1500, 10_000, 1000), (plans.For("starter", null), plans.For("growth", null), plans.For("enterprise", null),
            plans.For("internal", null)));
        Assert.Equal(300, plans.For("unknown", null));
        Assert.Equal(42, plans.For("growth", 42));
        Assert.Equal(0, plans.For("growth", 0));

        var custom = new PlanAllowances(" starter = 100 , growth=2000");
        Assert.Equal((100, 2000, 10_000), (custom.For("starter", null), custom.For("growth", null), custom.For("enterprise", null)));
        Assert.Equal(100, custom.For("unknown", null));
    }

    [Theory]
    [InlineData("starter")]
    [InlineData("starter=")]
    [InlineData("starter=-1")]
    [InlineData("=5")]
    [InlineData("starter=ten")]
    [InlineData("starter=99999999999")]
    public void Invalid_plan_settings_are_refused(string setting) =>
        Assert.Throws<FormatException>(() => new PlanAllowances(setting));
}
