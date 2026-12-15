using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;

namespace DemoAgent.IntegrationTests.Api;

/// <summary>TestServer has no client address; give every request one, as a real connection would have.</summary>
internal sealed class ClientAddress(string address = ClientAddress.Default) : IStartupFilter
{
    public const string Default = "192.0.2.1";

    private readonly IPAddress _address = IPAddress.Parse(address);

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use((context, nextMiddleware) =>
        {
            context.Connection.RemoteIpAddress ??= _address;
            return nextMiddleware(context);
        });
        next(app);
    };
}
