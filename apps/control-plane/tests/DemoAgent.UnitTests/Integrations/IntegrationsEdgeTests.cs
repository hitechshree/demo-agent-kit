extern alias integrations;

using System.Net;
using System.Net.Sockets;
using System.Text;
using integrations::DemoAgent.Integrations;
using integrations::DemoAgent.Integrations.Crm;
using integrations::DemoAgent.Integrations.Data;
using integrations::DemoAgent.Integrations.Webhooks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DemoAgent.UnitTests.Integrations;

/// <summary>Error paths of the webhook transport and dispatcher, plus small option and exception helpers.</summary>
public sealed class IntegrationsEdgeTests
{
    private const string Url = "https://hooks.tenant.test/demo";

    [Fact]
    public async Task Sender_reports_connection_failure_and_timeout_without_details()
    {
        var failing = Sender(new ThrowingHandler(new HttpRequestException(HttpRequestError.NameResolutionError, "boom")));
        var timingOut = Sender(new ThrowingHandler(new TaskCanceledException()));

        var failed = await failing.SendAsync(Url, "{}", "s", "brief.ready", Guid.Empty, default);
        var timedOut = await timingOut.SendAsync(Url, "{}", "s", "brief.ready", Guid.Empty, default);

        Assert.Equal(new WebhookAttempt(false, null, "connection failed: NameResolutionError"), failed);
        Assert.Equal(new WebhookAttempt(false, null, "timeout"), timedOut);
    }

    [Fact]
    public async Task Sender_does_not_follow_redirects()
    {
        var handler = new RecordingHandler().On(HttpMethod.Post, "/demo", HttpStatusCode.Found);

        var attempt = await Sender(handler).SendAsync(Url, "{}", "s", "brief.ready", Guid.Empty, default);

        Assert.Equal(new WebhookAttempt(false, 302, "HTTP 302 (redirects are not followed)"), attempt);
    }

    [Fact]
    public async Task Guard_handler_connects_only_to_allowed_addresses()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = AnswerOnceAsync(listener);

        using (var open = new HttpClient(new WebhookTargetGuard(true).CreateHandler()))
        {
            using var response = await open.PostAsync(new Uri($"http://127.0.0.1:{port}/hook"), new StringContent("{}"));
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        }

        await server;
        using var strict = new HttpClient(new WebhookTargetGuard(false).CreateHandler());
        await Assert.ThrowsAsync<HttpRequestException>(() => strict.PostAsync(new Uri($"http://127.0.0.1:{port}/hook"), new StringContent("{}")));
    }

    [Fact]
    public async Task Guard_handler_surfaces_refused_connections()
    {
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        using var client = new HttpClient(new WebhookTargetGuard(true).CreateHandler());
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(new Uri($"http://127.0.0.1:{port}/")));
    }

    [Fact]
    public async Task Dispatcher_keeps_going_when_one_delivery_throws()
    {
        var ops = new FakeOps();
        ops.Claims.Enqueue([new ClaimedDelivery(Guid.CreateVersion7(), Guid.CreateVersion7())]);
        await using var provider = new ServiceCollection().BuildServiceProvider(); // no processor: resolving throws
        var dispatcher = new WebhookDispatcher(ops, provider.GetRequiredService<IServiceScopeFactory>(), TestOptions.Create(),
            TimeProvider.System, NullLogger<WebhookDispatcher>.Instance);

        Assert.Equal(1, await dispatcher.RunOnceAsync(default));
    }

    [Fact]
    public async Task Dispatcher_loop_survives_poll_failures_and_stops_on_cancel()
    {
        var ops = new CountingOps();
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var options = TestOptions.Create();
        options.Value.WebhookPollSeconds = 1;
        using var dispatcher = new WebhookDispatcher(ops, provider.GetRequiredService<IServiceScopeFactory>(), options,
            TimeProvider.System, NullLogger<WebhookDispatcher>.Instance);

        await dispatcher.StartAsync(default);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (ops.Calls < 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        await dispatcher.StopAsync(default);
        Assert.True(ops.Calls >= 2, "the loop polled again after a failed poll");
    }

    [Fact]
    public void Crm_exception_constructors_default_to_permanent()
    {
        var inner = new InvalidOperationException("x");

        Assert.Equal(CrmFailure.Permanent, new CrmException().Failure);
        Assert.Equal("m", new CrmException("m").Message);
        var wrapped = new CrmException("m", inner);
        Assert.Same(inner, wrapped.InnerException);
        Assert.Null(wrapped.StatusCode);
        var transient = new CrmException(CrmFailure.Transient, "t", 503);
        Assert.Equal((CrmFailure.Transient, 503), (transient.Failure, transient.StatusCode));
    }

    [Fact]
    public void Options_expose_clients_and_vendor_urls()
    {
        var options = new IntegrationsOptions
        {
            HubSpotClientId = "h", HubSpotClientSecret = "hs", SalesforceClientId = "s", SalesforceClientSecret = "ss",
            ZohoClientId = "z", ZohoClientSecret = "zs", CrmConnectors = "LIVE",
        };

        Assert.Equal(("h", "hs"), options.Client("hubspot"));
        Assert.Equal(("s", "ss"), options.Client("salesforce"));
        Assert.Equal(("z", "zs"), options.Client("zoho"));
        Assert.Equal((null, null), options.Client("freshsales"));
        Assert.False(options.FakeConnectors);
        Assert.Equal("login.salesforce.com", options.SalesforceLogin.Host);
        Assert.Equal("accounts.zoho.com", options.ZohoAccounts.Host);
        Assert.True(new IntegrationsOptions().FakeConnectors);
    }

    [Fact]
    public void Delivery_errors_are_trimmed()
    {
        Assert.Null(DeliveryResult.Trim(null));
        Assert.Equal("short", DeliveryResult.Trim("short"));
        Assert.Equal(DeliveryResult.MaxErrorLength, DeliveryResult.Trim(new string('e', 500))!.Length);
    }

    private static WebhookSender Sender(HttpMessageHandler handler) =>
        new(new HttpClient(handler), new WebhookTargetGuard(false), TestOptions.Clock());

    private static async Task AnswerOnceAsync(TcpListener listener)
    {
        using var client = await listener.AcceptTcpClientAsync();
        var stream = client.GetStream();
        var buffer = new byte[4096];
        var read = 0;
        while (!Encoding.ASCII.GetString(buffer, 0, read).Contains("\r\n\r\n", StringComparison.Ordinal))
        {
            read += await stream.ReadAsync(buffer.AsMemory(read));
        }

        await stream.WriteAsync("HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n"u8.ToArray());
    }

    private sealed class ThrowingHandler(Exception error) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(error);
    }

    private sealed class CountingOps : IOpsQueries
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<ConsumedOAuthState?> ConsumeOAuthStateAsync(string type, string stateHash, CancellationToken ct) =>
            Task.FromResult<ConsumedOAuthState?>(null);

        public Task<IReadOnlyList<ClaimedDelivery>> ClaimDueWebhooksAsync(int limit, TimeSpan lease, CancellationToken ct) =>
            Interlocked.Increment(ref _calls) == 1
                ? throw new InvalidOperationException("database down")
                : Task.FromResult<IReadOnlyList<ClaimedDelivery>>([]);
    }
}
