using System.Text;
using DemoAgent.Meetings.Webhooks;
using DemoAgent.Shared.Http;
using Microsoft.AspNetCore.WebUtilities;

namespace DemoAgent.Meetings.EntryPoints.Slack;

/// <summary>
/// POST /v1/hooks/slack/commands: the <c>/demo-agent</c> slash command. Signature and timestamp are checked on the raw
/// body before anything else; a replayed signature inside the 5-minute window is answered without acting again.
/// Answers 200 with an ephemeral message (Slack shows non-200 answers as a generic failure). Without
/// SLACK_SIGNING_SECRET the endpoint answers 503.
/// </summary>
public static partial class SlackCommandEndpoint
{
    public const string Path = "/v1/hooks/slack/commands";
    public const int MaxBodyBytes = 16 * 1024;

    public static RouteHandlerBuilder MapSlackCommands(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.MapPost(Path, HandleAsync).AllowAnonymous().WithTags("Webhooks");
    }

    private static async Task<IResult> HandleAsync(HttpContext http, IWebhookDeduplicator dedup, SlackCommandService commands,
        TimeProvider clock, ILoggerFactory loggers, CancellationToken ct)
    {
        var logger = loggers.CreateLogger(typeof(SlackCommandEndpoint));
        if (http.RequestServices.GetService<SlackSignature>() is not { } signature)
        {
            return Problem(ErrorCodes.NoCapacity, 503, "Slack commands are not configured (SLACK_SIGNING_SECRET).");
        }

        var body = await BodyReader.ReadAsync(http.Request, MaxBodyBytes, ct).ConfigureAwait(false);
        if (body is null)
        {
            return Problem(ErrorCodes.ValidationFailed, 413, "Request body too large.");
        }

        var sent = http.Request.Headers["X-Slack-Signature"].ToString();
        var check = signature.Verify(http.Request.Headers["X-Slack-Request-Timestamp"].ToString(), sent, body, clock.GetUtcNow());
        if (check != SlackCheck.Valid)
        {
            LogRejected(logger, check.ToString());
            return Problem(ErrorCodes.Unauthorized, 401, "Invalid Slack signature or timestamp.");
        }

        if (!await dedup.TryBeginAsync("slack:" + sent, ct).ConfigureAwait(false))
        {
            LogDuplicate(logger);
            return Reply("This command was already received.");
        }

        var form = QueryHelpers.ParseQuery(Encoding.UTF8.GetString(body));
        var team = form.TryGetValue("team_id", out var t) ? t.ToString() : "";
        if (team.Length is 0 or > 40)
        {
            return Problem(ErrorCodes.ValidationFailed, 400, "team_id is missing.");
        }

        var request = new SlackRequest(team, form.TryGetValue("user_id", out var u) ? u.ToString() : "",
            form.TryGetValue("text", out var text) ? text.ToString() : "",
            form.TryGetValue("response_url", out var url) ? url.ToString() : null);
        try
        {
            return Reply(await commands.HandleAsync(request, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Type only: messages could carry request data (hard rule 12).
            LogFailed(logger, ex.GetType().Name);
            // Let Slack's retry (or the user's next try) act instead of being answered as a duplicate.
            await dedup.ForgetAsync("slack:" + sent, CancellationToken.None).ConfigureAwait(false);
            return Reply("Sorry, something went wrong. Please try again in a minute.");
        }
    }

    private static IResult Reply(string text) => Results.Json(new { response_type = "ephemeral", text });

    private static IResult Problem(string code, int status, string title) =>
        Results.Problem(type: ErrorCodes.TypeBase + code, title: title, statusCode: status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Slack command rejected: {Reason}")]
    private static partial void LogRejected(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Slack command replay ignored")]
    private static partial void LogDuplicate(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "Slack command failed: {Error}")]
    private static partial void LogFailed(ILogger logger, string error);
}
