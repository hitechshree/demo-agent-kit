extern alias meetings;

using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Seed;
using DemoAgent.IntegrationTests.Api;
using DemoAgent.IntegrationTests.Database;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Tenancy;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using meetings::DemoAgent.Meetings;
using meetings::DemoAgent.Meetings.EntryPoints.Calendar;
using meetings::DemoAgent.Meetings.EntryPoints.Slack;
using meetings::DemoAgent.Meetings.Messaging;
using meetings::DemoAgent.Meetings.Notifications;
using meetings::DemoAgent.Meetings.Scheduling;
using meetings::DemoAgent.Meetings.Transport;
using MeetingsProgram = meetings::Program;

namespace DemoAgent.IntegrationTests.Meetings;

/// <summary>
/// DemoAgent.Meetings in memory on a migrated, seeded database (tenant A = dev seed), with the fake transport, a
/// manual clock, and recording fakes for events, notices and one-shot jobs. The Quartz scheduler is off: tests run the
/// sweep and the service directly. Every log line is captured so tests can check no meeting URL is logged.
/// </summary>
public sealed class MeetingsFixture : IAsyncLifetime
{
    public static readonly string WebhookSecret = "whsec_" + Convert.ToBase64String(Encoding.UTF8.GetBytes("meetings-webhook-test-secret-0123"));
    private readonly string _scratch = Path.Combine(Path.GetTempPath(), "da-meet-" + Guid.NewGuid().ToString("N")[..8]);
    private WebApplicationFactory<MeetingsProgram>? _factory;

    public PostgresFixture Db { get; } = new();

    public ManualClock Clock { get; } = new(DateTimeOffset.UtcNow);

    public RecordingEvents Events { get; } = new();

    public RecordingNotifier Notifier { get; } = new();

    public RecordingScheduler Scheduler { get; } = new();

    public CapturingLogs Logs { get; } = new();

    // Entry points (task 2.5): Slack signing secret, recorded Slack posts, fake calendars.
    public const string SlackSecret = "slack-signing-secret-for-tests";

    public RecordingSlackPoster Slack { get; } = new();

    public FakeCalendarProvider Google => Factory.Services.GetServices<ICalendarProvider>().OfType<FakeCalendarProvider>().First(p => p.Name == "google");

    public FakeCalendarProvider Outlook => Factory.Services.GetServices<ICalendarProvider>().OfType<FakeCalendarProvider>().First(p => p.Name == "outlook");

    public string VaultPath => Path.Combine(_scratch, "vault.json");

#pragma warning disable CA1822 // reads naturally next to the instance members
    public Guid TenantA => DevSeeder.InternalTenantId;
#pragma warning restore CA1822

    public WebApplicationFactory<MeetingsProgram> Factory => _factory ?? throw new InvalidOperationException("Not initialised.");

    public FakeMeetingTransport Transport => Factory.Services.GetRequiredService<FakeMeetingTransport>();

    public async Task InitializeAsync()
    {
        await Db.InitializeAsync();
        await using (var seedDb = Db.CreateDb(Roles.App, DevSeeder.InternalTenantId))
        {
            await new DevSeeder(seedDb, new TenantContext(), new TenantProvisioner(Db.Ops),
                    new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), NullLogger<DevSeeder>.Instance)
                .SeedAsync(default);
        }

        _factory = new WebApplicationFactory<MeetingsProgram>().WithWebHostBuilder(web =>
        {
            web.UseSetting("DEPLOYMENT_ENVIRONMENT", "test");
            web.UseSetting("POSTGRES_CONNECTION", Db.ConnectionFor(Roles.App));
            web.UseSetting("POSTGRES_OPS_CONNECTION", Db.ConnectionFor(Roles.Ops));
            web.UseSetting("OIDC_AUTHORITY", "");
            web.UseSetting("OIDC_AUDIENCE", ApiFixture.Audience);
            web.UseSetting("SECRET_STORE_PATH", Path.Combine(_scratch, "vault.json"));
            web.UseSetting("PUBLIC_BASE_URL", "https://demo.test");
            web.UseSetting("RECALL_WEBHOOK_SECRET", WebhookSecret);
            web.UseSetting("REDIS_URL", "");
            web.UseSetting("RABBITMQ_URL", "");
            web.UseSetting("RECALL_API_KEY", "");
            web.UseSetting(MeetingsSetup.DisableSchedulerKey, "true");
            web.UseSetting("SLACK_SIGNING_SECRET", SlackSecret);
            web.UseSetting("MEETING_AGENT_EMAIL_DOMAIN", "agents.demo.test");
            web.UseSetting("ADMIN_CONSOLE_URL", "https://console.demo.test");
            web.ConfigureLogging(l => l.AddProvider(Logs));
            web.ConfigureTestServices(services =>
            {
                services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, ApiFixture.UseTestIssuer);
                services.AddSingleton<TimeProvider>(Clock);
                services.AddSingleton<IMeetingEvents>(Events);
                services.AddSingleton<INotifier>(Notifier);
                services.AddSingleton<IMeetingScheduler>(Scheduler);
                services.AddSingleton<ISlackPoster>(Slack);
                services.RemoveAll<ICalendarProvider>();
                services.AddSingleton<ICalendarProvider>(sp => new FakeCalendarProvider("google", Clock));
                services.AddSingleton<ICalendarProvider>(sp => new FakeCalendarProvider("outlook", Clock));
            });
        });
        _ = Factory.Server;
    }

    public async Task DisposeAsync()
    {
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }

        await Db.DisposeAsync();
        if (Directory.Exists(_scratch))
        {
            Directory.Delete(_scratch, recursive: true);
        }
    }

    public HttpClient Client(string role = "admin", Guid? tenant = null, Guid? subject = null)
    {
        var client = Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiFixture.Token(role, tenant ?? TenantA, (subject ?? DevSeeder.AdminUserId).ToString()));
        return client;
    }

    /// <summary>Runs <paramref name="work"/> with the service in a scope for tenant A (as the jobs and webhook do).</summary>
    public async Task<T> AsTenantAsync<T>(Func<MeetingBotService, Task<T>> work)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().Set(TenantA);
        return await work(scope.ServiceProvider.GetRequiredService<MeetingBotService>());
    }

    public Task<SweepResult> SweepAsync() => Factory.Services.GetRequiredService<MeetingSweep>().RunAsync(default);

    public Task<string?> BotColumnAsync(Guid botId, string column) =>
        Db.ScalarAsync<string>($"SELECT {column}::text FROM meetings.meeting_bots WHERE id = '{botId}'");
}

public sealed class RecordingSlackPoster : ISlackPoster
{
    public ConcurrentQueue<(Uri Url, string Text)> Posts { get; } = new();

    public Task PostAsync(Uri responseUrl, string text, CancellationToken ct)
    {
        Posts.Enqueue((responseUrl, text));
        return Task.CompletedTask;
    }
}

public sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    private long _ticks = start.UtcTicks;

    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

    public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
}

public sealed class RecordingEvents : IMeetingEvents
{
    public ConcurrentQueue<MeetingBotStateChanged> States { get; } = new();

    public ConcurrentQueue<(Guid SessionId, MeetingCommandCommand Command)> Commands { get; } = new();

    public Task PublishStateAsync(MeetingBotStateChanged change, CancellationToken ct)
    {
        States.Enqueue(change);
        return Task.CompletedTask;
    }

    public Task SendCommandAsync(Guid sessionId, MeetingCommand command, CancellationToken ct)
    {
        Commands.Enqueue((sessionId, command.Command));
        return Task.CompletedTask;
    }
}

public sealed class RecordingNotifier : INotifier
{
    public ConcurrentQueue<MeetingNotice> Notices { get; } = new();

    public Task NotifyAsync(MeetingNotice notice, CancellationToken ct)
    {
        Notices.Enqueue(notice);
        return Task.CompletedTask;
    }
}

public sealed class RecordingScheduler : IMeetingScheduler
{
    public ConcurrentQueue<(string Kind, Guid TenantId, Guid BotId, DateTimeOffset At)> Jobs { get; } = new();

    public Task ScheduleJoinAsync(Guid tenantId, Guid meetingBotId, DateTimeOffset at, CancellationToken ct)
    {
        Jobs.Enqueue(("join", tenantId, meetingBotId, at));
        return Task.CompletedTask;
    }

    public Task ScheduleWaitingRoomCheckAsync(Guid tenantId, Guid meetingBotId, DateTimeOffset at, CancellationToken ct)
    {
        Jobs.Enqueue(("waiting-room", tenantId, meetingBotId, at));
        return Task.CompletedTask;
    }
}

/// <summary>Keeps every formatted log line and every structured value.</summary>
public sealed class CapturingLogs : ILoggerProvider
{
    public ConcurrentQueue<string> Lines { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Logger(this);

    public void Dispose()
    {
    }

    private sealed class Logger(CapturingLogs owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var values = state is IEnumerable<KeyValuePair<string, object?>> pairs
                ? string.Join(' ', pairs.Select(p => $"{p.Key}={p.Value}"))
                : "";
            owner.Lines.Enqueue($"{formatter(state, exception)} | {values} | {exception}");
        }
    }
}
