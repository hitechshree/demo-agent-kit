extern alias meetings;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Quartz;
using meetings::DemoAgent.Meetings.Scheduling;

namespace DemoAgent.UnitTests.Meetings;

public sealed class MeetingSchedulerTests
{
    [Fact]
    public async Task One_shot_jobs_carry_the_tenant_and_bot_and_replace_earlier_ones()
    {
        var services = new ServiceCollection().AddLogging(l => l.SetMinimumLevel(LogLevel.Warning));
        services.AddQuartz();
        await using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<ISchedulerFactory>();
        var scheduler = new QuartzMeetingScheduler(factory);
        var tenant = Guid.CreateVersion7();
        var bot = Guid.CreateVersion7();
        var at = DateTimeOffset.UtcNow.AddHours(1);

        await scheduler.ScheduleJoinAsync(tenant, bot, at.AddMinutes(-5), default);
        await scheduler.ScheduleJoinAsync(tenant, bot, at, default);
        await scheduler.ScheduleWaitingRoomCheckAsync(tenant, bot, at.AddMinutes(10), default);

        var quartz = await factory.GetScheduler();
        var keys = await quartz.GetJobKeys(GroupMatcher<JobKey>.GroupEquals("meetings"));
        Assert.Equal(2, keys.Count);
        var join = await quartz.GetJobDetail(new JobKey($"join-{bot}", "meetings"));
        Assert.Equal(typeof(JoinMeetingJob), join!.JobType.Type);
        Assert.Equal(tenant.ToString(), join.JobDataMap.GetString(QuartzMeetingScheduler.TenantKey));
        Assert.Equal(bot.ToString(), join.JobDataMap.GetString(QuartzMeetingScheduler.BotKey));
        var trigger = await quartz.GetTrigger(new TriggerKey($"join-{bot}", "meetings"));
        Assert.Equal(at.ToUnixTimeSeconds(), trigger!.StartTimeUtc.ToUnixTimeSeconds());
        var wait = await quartz.GetJobDetail(new JobKey($"waiting-room-{bot}", "meetings"));
        Assert.Equal(typeof(WaitingRoomTimeoutJob), wait!.JobType.Type);
        await quartz.Shutdown();
    }
}
