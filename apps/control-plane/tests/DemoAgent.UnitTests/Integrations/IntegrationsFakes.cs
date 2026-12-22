extern alias integrations;

using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using DemoAgent.Shared.Secrets;
using integrations::DemoAgent.Integrations;
using integrations::DemoAgent.Integrations.Data;

namespace DemoAgent.UnitTests.Integrations;

/// <summary>Secret store in memory.</summary>
internal sealed class MemorySecrets : ISecretStore
{
    public ConcurrentDictionary<string, IReadOnlyDictionary<string, string>> Values { get; } = new(StringComparer.Ordinal);

    public Task<IReadOnlyDictionary<string, string>?> GetAsync(string secretRef, CancellationToken ct) =>
        Task.FromResult(Values.TryGetValue(secretRef, out var v) ? v : null);

    public Task SetAsync(string secretRef, IReadOnlyDictionary<string, string> value, CancellationToken ct)
    {
        Values[secretRef] = new Dictionary<string, string>(value, StringComparer.Ordinal);
        return Task.CompletedTask;
    }
}

/// <summary>Integration store in memory with the same idempotency rules as the SQL store.</summary>
internal sealed class MemoryStore : IIntegrationStore
{
    public List<IntegrationRecord> Integrations { get; } = [];

    public Dictionary<Guid, LeadSource> Leads { get; } = [];

    public Dictionary<Guid, DeliveryRecord> Deliveries { get; } = [];

    public Dictionary<Guid, DeliveryResult> Results { get; } = [];

    public Dictionary<Guid, (string Status, JsonObject Detail)> BriefSync { get; } = [];

    public Dictionary<Guid, string?> LastErrors { get; } = [];

    public IntegrationRecord Add(Guid tenant, string type, JsonObject? config = null, string? secretRef = null, string status = "connected")
    {
        var record = new IntegrationRecord(Guid.CreateVersion7(), tenant, type, config ?? [], secretRef, status);
        Integrations.Add(record);
        return record;
    }

    public Task<IReadOnlyList<IntegrationRecord>> ConnectedAsync(Guid tenantId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<IntegrationRecord>>([.. Integrations.Where(i => i.TenantId == tenantId && i.Status == "connected")]);

    public Task<IntegrationRecord?> FindAsync(Guid tenantId, Guid integrationId, CancellationToken ct) =>
        Task.FromResult(Integrations.FirstOrDefault(i => i.TenantId == tenantId && i.Id == integrationId));

    public Task<IntegrationRecord> UpsertCrmAsync(Guid tenantId, string type, JsonObject config, string secretRef, CancellationToken ct)
    {
        var existing = Integrations.FindIndex(i => i.TenantId == tenantId && i.Type == type && i.Status != "disconnected");
        var record = new IntegrationRecord(existing >= 0 ? Integrations[existing].Id : Guid.CreateVersion7(), tenantId, type, config,
            secretRef, "connected");
        if (existing >= 0)
        {
            Integrations[existing] = record;
        }
        else
        {
            Integrations.Add(record);
        }

        return Task.FromResult(record);
    }

    public Task UpdateIntegrationAsync(Guid tenantId, Guid integrationId, JsonObject config, string status, string? lastError,
        CancellationToken ct)
    {
        var index = Integrations.FindIndex(i => i.TenantId == tenantId && i.Id == integrationId);
        if (index >= 0)
        {
            Integrations[index] = Integrations[index] with { Config = config, Status = status };
            LastErrors[integrationId] = lastError;
        }

        return Task.CompletedTask;
    }

    public Task<LeadSource?> LeadAsync(Guid tenantId, Guid briefId, CancellationToken ct) =>
        Task.FromResult(Leads.GetValueOrDefault(briefId));

    public Task<(DeliveryRecord Delivery, bool Created)> StartDeliveryAsync(Guid tenantId, NewDelivery delivery, CancellationToken ct)
    {
        var existing = Deliveries.Values.FirstOrDefault(d => d.IntegrationId == delivery.IntegrationId && d.EventId == delivery.EventId);
        if (existing is not null)
        {
            return Task.FromResult((existing, false));
        }

        var record = new DeliveryRecord(Guid.CreateVersion7(), tenantId, delivery.IntegrationId, delivery.Kind, delivery.EventType,
            delivery.EventId, delivery.SessionId, delivery.PayloadJson, "pending", 0);
        Deliveries[record.Id] = record;
        return Task.FromResult((record, true));
    }

    public Task<DeliveryRecord?> LoadDeliveryAsync(Guid tenantId, Guid deliveryId, CancellationToken ct) =>
        Task.FromResult(Deliveries.TryGetValue(deliveryId, out var d) && d.TenantId == tenantId ? d : null);

    public Task FinishAttemptAsync(Guid tenantId, Guid deliveryId, DeliveryResult result, CancellationToken ct)
    {
        Results[deliveryId] = result;
        Deliveries[deliveryId] = Deliveries[deliveryId] with { Status = result.Status, Attempts = result.Attempts };
        return Task.CompletedTask;
    }

    public Task SetBriefSyncAsync(Guid tenantId, Guid briefId, string status, JsonObject detail, CancellationToken ct)
    {
        BriefSync[briefId] = (status, detail);
        return Task.CompletedTask;
    }
}

internal sealed class FakeOps : IOpsQueries
{
    public Dictionary<string, ConsumedOAuthState> States { get; } = new(StringComparer.Ordinal);

    public Queue<IReadOnlyList<ClaimedDelivery>> Claims { get; } = new();

    public Task<ConsumedOAuthState?> ConsumeOAuthStateAsync(string type, string stateHash, CancellationToken ct) =>
        Task.FromResult(States.Remove(type + ":" + stateHash, out var s) ? s : null);

    public Task<IReadOnlyList<ClaimedDelivery>> ClaimDueWebhooksAsync(int limit, TimeSpan lease, CancellationToken ct) =>
        Task.FromResult(Claims.Count > 0 ? Claims.Dequeue() : (IReadOnlyList<ClaimedDelivery>)[]);
}

/// <summary>An HTTP handler that records requests (with bodies) and answers from a script, in order or by route.</summary>
internal sealed class RecordingHandler : HttpMessageHandler
{
    private readonly List<Func<HttpRequestMessage, HttpResponseMessage?>> _routes = [];

    public List<(HttpMethod Method, Uri Uri, string? Body, HttpRequestMessage Request)> Requests { get; } = [];

    /// <summary>Answers requests whose method and path+query contain <paramref name="pathPart"/>; the first match wins.</summary>
    public RecordingHandler On(HttpMethod method, string pathPart, HttpStatusCode status, string? json = null)
    {
        _routes.Add(r => r.Method == method && r.RequestUri!.PathAndQuery.Contains(pathPart, StringComparison.Ordinal)
            ? Response(status, json)
            : null);
        return this;
    }

    public RecordingHandler OnceThen(HttpMethod method, string pathPart, params (HttpStatusCode Status, string? Json)[] answers)
    {
        var queue = new Queue<(HttpStatusCode, string?)>(answers);
        _routes.Add(r => r.Method == method && r.RequestUri!.PathAndQuery.Contains(pathPart, StringComparison.Ordinal) && queue.Count > 0
            ? Response(queue.Peek().Item1, queue.Dequeue().Item2)
            : null);
        return this;
    }

    public string BodyOf(string pathPart) => Requests.First(r => r.Uri.PathAndQuery.Contains(pathPart, StringComparison.Ordinal)).Body!;

    public JsonNode JsonOf(string pathPart) => JsonNode.Parse(BodyOf(pathPart))!;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add((request.Method, request.RequestUri!, body, request));
        foreach (var route in _routes)
        {
            if (route(request) is { } response)
            {
                return response;
            }
        }

        return Response(HttpStatusCode.NotFound, null);
    }

    private static HttpResponseMessage Response(HttpStatusCode status, string? json) => new(status)
    {
        Content = json is null ? new StringContent(string.Empty) : new StringContent(json, Encoding.UTF8, "application/json"),
    };
}

internal static class TestOptions
{
    public static Microsoft.Extensions.Options.IOptions<IntegrationsOptions> Create(int retryDelayMs = 0) =>
        Microsoft.Extensions.Options.Options.Create(new IntegrationsOptions
        {
            AppConnection = "Host=x", OpsConnection = "Host=x", CrmRetryBaseDelayMs = retryDelayMs,
            PublicBaseUrl = "https://api.demo.test", AdminConsoleUrl = "https://console.demo.test",
        });

    public static TestClock Clock() => new(new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero));
}

/// <summary>A settable clock.</summary>
internal sealed class TestClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now;

    public void Advance(TimeSpan by) => Now += by;
}
