extern alias postprocessing;

using System.Diagnostics.Metrics;
using DemoAgent.Shared.Email;
using DemoAgent.Shared.Messaging;
using DemoAgent.Shared.Metering;
using DemoAgent.Shared.Secrets;
using DemoAgent.Shared.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using postprocessing::DemoAgent.PostProcessing;
using postprocessing::DemoAgent.PostProcessing.Briefs;
using postprocessing::DemoAgent.PostProcessing.Delivery;
using postprocessing::DemoAgent.PostProcessing.Llm;
using postprocessing::DemoAgent.PostProcessing.Messaging;
using postprocessing::DemoAgent.PostProcessing.Metering;
using postprocessing::DemoAgent.PostProcessing.Sessions;
using postprocessing::DemoAgent.PostProcessing.Transcripts;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace DemoAgent.IntegrationTests.PostProcessing;

/// <summary>
/// The real PostProcessing brief pipeline over a database (app role, RLS) with a scripted model, a capturing publisher
/// and no email or Slack: meeting briefs (ADR 0035) and the task 2.7 meeting lifecycle scenarios.
/// </summary>
internal sealed class MeetingBriefRig(NpgsqlDataSource app, string modelAnswer = "{}")
{
    public ScriptedLlm Llm { get; } = new(modelAnswer);

    public CapturingPublisher Publisher { get; } = new();

    public PostgresSessionDataStore Store { get; } = new(app);

    private static PostProcessingOptions Settings => new() { SettleSeconds = 0, AdminConsoleUrl = "https://console.test" };

    public MeetingEndedHandler MeetingEnded() =>
        new(Store, Pipeline(), MsOptions.Create(Settings), TimeProvider.System, NullLogger<MeetingEndedHandler>.Instance);

    public SessionCompletedHandler Pipeline()
    {
        var schema = new BriefSchema();
        var options = MsOptions.Create(Settings);
        var metrics = new PostProcessingMetrics(new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>());
        return new SessionCompletedHandler(Store,
            new BriefService(new TranscriptSource(new FileObjectStore(Path.GetTempPath()), NullLogger<TranscriptSource>.Instance),
                new BriefGenerator(Llm, schema, NullLogger<BriefGenerator>.Instance), schema, options, TimeProvider.System,
                NullLogger<BriefService>.Instance),
            new BriefDelivery(new NoEmail(), new NoSlack(), new FileSecretStore(Path.Combine(Path.GetTempPath(), "none.json")), metrics,
                NullLogger<BriefDelivery>.Instance),
            new UsageMeter(new PostgresUsageStore(app), new NoEmail(), new PlanAllowances(null), metrics, options, TimeProvider.System,
                NullLogger<UsageMeter>.Instance),
            Publisher, metrics, options, TimeProvider.System, NullLogger<SessionCompletedHandler>.Instance);
    }

    internal sealed class ScriptedLlm(string answer) : ILlmClient
    {
        public List<int> Calls { get; } = [];

        public string Model => "fake/brief-model";

        public Task<string> CompleteJsonAsync(IReadOnlyList<LlmMessage> messages, CancellationToken ct)
        {
            Calls.Add(messages.Count);
            return Task.FromResult(answer);
        }
    }

    internal sealed class CapturingPublisher : IMessagePublisher
    {
        public int Count { get; private set; }

        public Task<bool> PublishAsync<T>(string exchange, string routingKey, T message, bool mandatory, TimeSpan? expiration, CancellationToken ct)
        {
            Count++;
            return Task.FromResult(true);
        }
    }

    private sealed class NoEmail : IEmailSender
    {
        public bool Enabled => false;

        public Task SendAsync(EmailMessage message, CancellationToken ct) => throw new InvalidOperationException("no email in tests");
    }

    private sealed class NoSlack : ISlackNotifier
    {
        public Task PostAsync(string webhookUrl, string payloadJson, CancellationToken ct) => throw new InvalidOperationException("no slack in tests");
    }
}
