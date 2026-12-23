using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Shared.Egress;

namespace DemoAgent.Core.Api.Services;

/// <summary>
/// Publishes a target app's current <c>url_allowlist</c> to the egress proxy's Redis keys after every create or
/// update (ADR 0044), so a narrowed allowlist applies to the app's live sessions at once. The database change has
/// already been committed: a Redis failure is retried a few times, then logged; <see cref="AppEgressReconciler"/>
/// republishes every app's allowlist from the database on a short interval, so a failed publish is repaired within
/// one reconcile pass instead of leaving live sessions on an older, possibly wider list.
/// </summary>
internal sealed partial class AppEgressSync
{
    /// <summary>Waits before the second and third attempts.</summary>
    internal static readonly IReadOnlyList<TimeSpan> DefaultRetryDelays = [TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1)];

    private readonly IEgressAllowlistStore _store;
    private readonly ILogger<AppEgressSync> _logger;
    private readonly TimeProvider _clock;
    private readonly IReadOnlyList<TimeSpan> _retryDelays;

    public AppEgressSync(IEgressAllowlistStore store, ILogger<AppEgressSync> logger, TimeProvider clock)
        : this(store, logger, clock, DefaultRetryDelays)
    {
    }

    internal AppEgressSync(IEgressAllowlistStore store, ILogger<AppEgressSync> logger, TimeProvider clock,
        IReadOnlyList<TimeSpan> retryDelays)
    {
        _store = store;
        _logger = logger;
        _clock = clock;
        _retryDelays = retryDelays;
    }

    /// <summary>True when the allowlist reached Redis; false when every attempt failed (the reconciler repairs it).</summary>
    public async Task<bool> PublishAsync(TargetApp app, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(app);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await _store.PublishAppAsync(app.Id, app.UrlAllowlist, ct).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex) when (IsTransient(ex))
            {
                if (attempt >= _retryDelays.Count)
                {
                    LogPublishFailed(app.Id, attempt + 1, ex.GetType().Name);
                    return false;
                }

                await Task.Delay(_retryDelays[attempt], _clock, ct).ConfigureAwait(false);
            }
        }
    }

    internal static bool IsTransient(Exception ex) =>
        ex is StackExchange.Redis.RedisException or TimeoutException or ObjectDisposedException;

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Publishing the egress allowlist of app {AppId} failed after {Attempts} attempts ({Error}); the reconcile pass will retry")]
    private partial void LogPublishFailed(Guid appId, int attempts, string error);
}
