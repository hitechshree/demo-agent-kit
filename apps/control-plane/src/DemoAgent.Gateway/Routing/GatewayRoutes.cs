using Yarp.ReverseProxy.Configuration;

namespace DemoAgent.Gateway.Routing;

/// <summary>
/// The Gateway's routes (built in code from <see cref="GatewayOptions"/>). Anonymous routes: session creation (widget
/// key or link token, checked by Core.Api), provider webhooks (signature checked by the service), OpenAPI, signed
/// slide images (ADR 0032), the stage page and widget assets, the Slack slash command (signed, checked by Meetings)
/// and the widget's meeting join (widget key, checked by Meetings; ADR 0034). Everything else under /v1 needs a valid
/// admin JWT with a tenant claim.
/// </summary>
public static class GatewayRoutes
{
    public const string SignedInPolicy = "signed-in";
    public const string Anonymous = "Anonymous";

    public const string CoreCluster = "core-api";
    public const string MeetingsCluster = "meetings";
    public const string IntegrationsCluster = "integrations";
    public const string StageCluster = "stage";
    public const string WidgetCluster = "widget-assets";

    public static IReadOnlyList<RouteConfig> Routes() =>
    [
        Route("sessions-create", "/v1/sessions", CoreCluster, Anonymous, order: 0, methods: ["POST"]),
        Route("openapi", "/v1/openapi.json", CoreCluster, Anonymous, order: 0, methods: ["GET"]),
        // Slide images for the stage page's <img>: the signed URL is the grant, checked by Core.Api (ADR 0032).
        Route("slides", "/v1/slides/{**rest}", CoreCluster, Anonymous, order: 0, methods: ["GET"]),
        Route("hooks-meeting", "/v1/hooks/meeting-provider", MeetingsCluster, Anonymous, order: 0),
        Route("hooks-slack-commands", "/v1/hooks/slack/commands", MeetingsCluster, Anonymous, order: 0, methods: ["POST"]),
        Route("meetings-widget-join", "/v1/meetings/bots", MeetingsCluster, Anonymous, order: 0, methods: ["POST"],
            header: "X-Widget-Key"),
        Route("hooks", "/v1/hooks/{**rest}", IntegrationsCluster, Anonymous, order: 10),
        Route("meetings", "/v1/meetings/{**rest}", MeetingsCluster, SignedInPolicy, order: 10),
        Route("api", "/v1/{**rest}", CoreCluster, SignedInPolicy, order: 100),
        Route("stage", "/stage/{**rest}", StageCluster, Anonymous, order: 10),
        Route("widget", "/widget/{**rest}", WidgetCluster, Anonymous, order: 10),
    ];

    public static IReadOnlyList<ClusterConfig> Clusters(GatewayOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return
        [
            Cluster(CoreCluster, options.CoreApiUrl),
            Cluster(MeetingsCluster, options.MeetingsUrl),
            Cluster(IntegrationsCluster, options.IntegrationsUrl),
            Cluster(StageCluster, options.StageUrl),
            Cluster(WidgetCluster, string.IsNullOrWhiteSpace(options.WidgetAssetsUrl) ? options.StageUrl : options.WidgetAssetsUrl),
        ];
    }

    private static RouteConfig Route(string id, string path, string cluster, string policy, int order,
        IReadOnlyList<string>? methods = null, string? header = null) => new()
    {
        RouteId = id,
        ClusterId = cluster,
        Order = order,
        AuthorizationPolicy = policy,
        Match = new RouteMatch
        {
            Path = path,
            Methods = methods,
            Headers = header is null ? null : [new RouteHeader { Name = header, Mode = HeaderMatchMode.Exists }],
        },
    };

    private static ClusterConfig Cluster(string id, string address) => new()
    {
        ClusterId = id,
        Destinations = new Dictionary<string, DestinationConfig>(StringComparer.Ordinal)
        {
            ["primary"] = new() { Address = address },
        },
    };
}
