using DemoAgent.Meetings.Data;
using DemoAgent.Meetings.Transport;
using DemoAgent.Shared.Http;
using DemoAgent.Shared.Tenancy;

namespace DemoAgent.Meetings.Webhooks;

/// <summary>
/// POST /v1/hooks/meeting-provider (03-api.md section 4.4): signature and timestamp first, then idempotency on the
/// provider event id, then the bot status event. The bot's tenant is looked up from the provider bot id (ops role)
/// and set on the request scope, like a widget key (ADR 0024). Unknown events and bots are logged and acknowledged.
/// </summary>
public static partial class WebhookEndpoint
{
    public const string Path = "/v1/hooks/meeting-provider";
    public const int MaxBodyBytes = 64 * 1024;

    public static RouteHandlerBuilder MapMeetingWebhook(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.MapPost(Path, HandleAsync).AllowAnonymous().WithTags("Webhooks");
    }

    private static async Task<IResult> HandleAsync(HttpContext http,
        IWebhookDeduplicator dedup, OpsStore ops, IMeetingTransport transport, TenantContext tenant,
        MeetingBotService service, TimeProvider clock, ILoggerFactory loggers, CancellationToken ct)
    {
        var logger = loggers.CreateLogger(typeof(WebhookEndpoint));
        if (http.RequestServices.GetService<WebhookSignature>() is not { } signature)
        {
            return Problem(ErrorCodes.NoCapacity, 503, "Webhooks are not configured (RECALL_WEBHOOK_SECRET).");
        }

        var body = await ReadBodyAsync(http.Request, ct).ConfigureAwait(false);
        if (body is null)
        {
            return Problem(ErrorCodes.ValidationFailed, 413, "Webhook body too large.");
        }

        var headers = http.Request.Headers;
        var id = Header(headers, "webhook-id", "svix-id");
        var check = signature.Verify(id, Header(headers, "webhook-timestamp", "svix-timestamp"),
            Header(headers, "webhook-signature", "svix-signature"), body, clock.GetUtcNow());
        if (check != WebhookCheck.Valid)
        {
            LogRejected(logger, check.ToString());
            return Problem(ErrorCodes.Unauthorized, 401, "Invalid webhook signature or timestamp.");
        }

        if (!await dedup.TryBeginAsync(id!, ct).ConfigureAwait(false))
        {
            LogDuplicate(logger);
            return Results.Ok(new { status = "duplicate" });
        }

        try
        {
            return await ProcessAsync(body, ops, transport, tenant, service, logger, ct).ConfigureAwait(false);
        }
        catch
        {
            // Not handled: let the provider's retry through.
            await dedup.ForgetAsync(id!, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<IResult> ProcessAsync(byte[] body, OpsStore ops, IMeetingTransport transport, TenantContext tenant,
        MeetingBotService service, ILogger logger, CancellationToken ct)
    {
        var evt = ProviderEvent.Parse(body);
        if (evt is null)
        {
            return Problem(ErrorCodes.ValidationFailed, 400, "Not a bot status event.");
        }

        if (evt.State is not { } state)
        {
            LogIgnored(logger, evt.EventType.Length > 64 ? evt.EventType[..64] : evt.EventType);
            return Results.Ok(new { status = "ignored" });
        }

        if (await ops.FindByProviderBotAsync(transport.ProviderName, evt.ProviderBotId, ct).ConfigureAwait(false) is not { } bot)
        {
            LogUnknownBot(logger);
            return Results.Ok(new { status = "unknown_bot" });
        }

        tenant.Set(bot.TenantId);
        var applied = await service.ApplyProviderStateAsync(bot.BotId, state, evt.Detail, ct).ConfigureAwait(false);
        return Results.Ok(new { status = applied ? "applied" : "ignored" });
    }

    private static async Task<byte[]?> ReadBodyAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength > MaxBodyBytes)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxBodyBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static string? Header(IHeaderDictionary headers, string name, string legacy) =>
        headers.TryGetValue(name, out var value) ? value.ToString()
        : headers.TryGetValue(legacy, out var old) ? old.ToString() : null;

    private static IResult Problem(string code, int status, string title) =>
        Results.Problem(type: ErrorCodes.TypeBase + code, title: title, statusCode: status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Meeting webhook rejected: {Reason}")]
    private static partial void LogRejected(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Meeting webhook replay ignored")]
    private static partial void LogDuplicate(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Meeting webhook event {EventType} ignored")]
    private static partial void LogIgnored(ILogger logger, string eventType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Meeting webhook for an unknown bot ignored")]
    private static partial void LogUnknownBot(ILogger logger);
}
