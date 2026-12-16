using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Shared.Egress;

namespace DemoAgent.Core.Api.Services;

/// <summary>
/// Publishes a target app's current <c>url_allowlist</c> to the egress proxy's Redis keys after every create or
/// update (ADR 0044), so a narrowed allowlist applies to the app's live sessions at once. The database change has
/// already been committed: a Redis failure is logged, and live sessions keep the snapshot taken at assignment.
/// </summary>
internal sealed partial class AppEgressSync(IEgressAllowlistStore store, ILogger<AppEgressSync> logger)
{
    public async Task PublishAsync(TargetApp app, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(app);
        try
        {
            await store.PublishAppAsync(app.Id, app.UrlAllowlist, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is StackExchange.Redis.RedisException or TimeoutException)
        {
            LogPublishFailed(app.Id, ex.GetType().Name);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Publishing the egress allowlist of app {AppId} failed ({Error})")]
    private partial void LogPublishFailed(Guid appId, string error);
}
