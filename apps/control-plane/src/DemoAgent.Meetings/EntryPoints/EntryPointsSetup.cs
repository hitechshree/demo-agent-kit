using DemoAgent.Meetings.EntryPoints.Calendar;
using DemoAgent.Meetings.EntryPoints.Settings;
using DemoAgent.Meetings.EntryPoints.Slack;
using DemoAgent.Meetings.EntryPoints.Widget;
using StackExchange.Redis;

namespace DemoAgent.Meetings.EntryPoints;

/// <summary>Registration of the meeting entry points (task 2.5, ADR 0034): Slack, calendars, widget joins, settings.</summary>
public static class EntryPointsSetup
{
    public static readonly TimeSpan ProviderTimeout = TimeSpan.FromSeconds(15);

    public static IServiceCollection AddEntryPoints(this IServiceCollection services, MeetingsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        services.AddSingleton<EntryPointProtector>();
        services.AddScoped<BotStatusRelay>();
        services.AddScoped<AgentAddress>();
        services.AddScoped<EntrySettingsService>();

        services.AddSingleton(new SlackHosts(options.SlackWebhookHosts));
        services.AddHttpClient<ISlackPoster, HttpSlackPoster>(http => http.Timeout = BotStatusRelay.PostTimeout)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        if (!string.IsNullOrWhiteSpace(options.SlackSigningSecret))
        {
            services.AddSingleton(new SlackSignature(options.SlackSigningSecret));
        }

        services.AddScoped<SlackCommandService>();

        services.AddScoped<WidgetMeetingJoin>();
        if (string.IsNullOrWhiteSpace(options.RedisUrl))
        {
            services.AddSingleton<IVisitorDailyQuota, MemoryVisitorDailyQuota>();
        }
        else
        {
            services.AddSingleton<IVisitorDailyQuota>(sp => new RedisVisitorDailyQuota(sp.GetRequiredService<IConnectionMultiplexer>()));
        }

        services.AddHttpClient<GoogleCalendarProvider>(http => http.Timeout = ProviderTimeout);
        services.AddHttpClient<OutlookCalendarProvider>(http => http.Timeout = ProviderTimeout);
        services.AddTransient<ICalendarProvider>(sp => sp.GetRequiredService<GoogleCalendarProvider>());
        services.AddTransient<ICalendarProvider>(sp => sp.GetRequiredService<OutlookCalendarProvider>());
        services.AddScoped<CalendarProviders>();
        services.AddScoped<CalendarConnectionService>();
        services.AddScoped<CalendarSync>();
        services.AddSingleton<CalendarPoller>();
        return services;
    }

    /// <summary>Calendar polling interval (CALENDAR_POLL_INTERVAL_MIN, 1-60 minutes).</summary>
    public static TimeSpan PollInterval(MeetingsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return TimeSpan.FromMinutes(Math.Clamp(options.CalendarPollIntervalMinutes, 1, 60));
    }

    public static WebApplication UseEntryPoints(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapEntryPoints();
        app.MapSlackCommands();
        return app;
    }
}
