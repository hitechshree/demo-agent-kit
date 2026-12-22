extern alias gateway;

using System.Net;
using DemoAgent.IntegrationTests.Api;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Yarp.ReverseProxy.Forwarder;
using GatewayEntry = gateway::DemoAgent.Gateway.GatewayOptions;

namespace DemoAgent.IntegrationTests.Gateway;

/// <summary>
/// The real Gateway in memory, forwarding to the in-memory Core.Api of <see cref="ApiFixture"/>; stage, meetings and
/// integrations are stubs that echo which upstream answered.
/// </summary>
internal static class GatewayHost
{
    public static WebApplicationFactory<GatewayEntry> Create(ApiFixture api, IReadOnlyDictionary<string, string?>? settings = null)
    {
        ArgumentNullException.ThrowIfNull(api);
        return new WebApplicationFactory<GatewayEntry>().WithWebHostBuilder(web =>
        {
            web.UseSetting("DEPLOYMENT_ENVIRONMENT", "test");
            web.UseSetting("OIDC_AUTHORITY", "");
            web.UseSetting("OIDC_AUDIENCE", ApiFixture.Audience);
            web.UseSetting("IP_HASH_KEY", "gateway-test-key");
            web.UseSetting("REDIS_URL", "");
            web.UseSetting("CORE_API_URL", "http://core-api");
            web.UseSetting("STAGE_URL", "http://stage");
            web.UseSetting("MEETINGS_URL", "http://meetings");
            web.UseSetting("INTEGRATIONS_URL", "http://integrations");
            foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
            {
                web.UseSetting(key, value);
            }

            web.ConfigureTestServices(services =>
            {
                services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, ApiFixture.UseTestIssuer);
                services.AddSingleton<IForwarderHttpClientFactory>(new Upstreams(api.Factory.Server.CreateHandler()));
                services.AddSingleton<IStartupFilter>(new ClientAddress());
            });
        });
    }

    private sealed class Upstreams(HttpMessageHandler coreApi) : IForwarderHttpClientFactory
    {
        public HttpMessageInvoker CreateClient(ForwarderHttpClientContext context) => new(new Router(coreApi), disposeHandler: false);
    }

    private sealed class Router(HttpMessageHandler coreApi) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _core = new(coreApi, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var host = request.RequestUri?.Host ?? string.Empty;
            if (host == "core-api")
            {
                return _core.SendAsync(request, cancellationToken);
            }

            var echo = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"{host} {request.RequestUri?.AbsolutePath}"),
            };
            echo.Headers.Add("X-Upstream", host);
            if (request.Headers.TryGetValues("X-Forwarded-For", out var forwarded))
            {
                echo.Headers.Add("X-Seen-Forwarded-For", forwarded);
            }

            return Task.FromResult(echo);
        }
    }
}
