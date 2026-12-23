using DemoAgent.Core.Api.Data;
using DemoAgent.Shared.Egress;
using Npgsql;

namespace DemoAgent.Core.Api.Services;

/// <summary>One app's id and current allowlist, as stored in <c>core.target_apps</c>.</summary>
internal sealed record AppAllowlist(Guid AppId, IReadOnlyList<string> UrlAllowlist);

/// <summary>Reads every app's current allowlist, a page at a time in id order (cross-tenant).</summary>
internal interface IAppAllowlistSource
{
    Task<IReadOnlyList<AppAllowlist>> PageAsync(Guid after, int limit, CancellationToken ct);
}

/// <summary>
/// <see cref="IAppAllowlistSource"/> through the ops role (BYPASSRLS, ADR 0041): the reconciler must see every
/// tenant's apps. One parameterised, read-only statement.
/// </summary>
internal sealed class OpsAppAllowlistSource(OpsDataSource ops) : IAppAllowlistSource
{
    internal const string PageSql = "SELECT id, url_allowlist FROM core.target_apps WHERE id > $1 ORDER BY id LIMIT $2";

    public async Task<IReadOnlyList<AppAllowlist>> PageAsync(Guid after, int limit, CancellationToken ct)
    {
        await using var command = ops.CreateCommand(PageSql);
        command.Parameters.Add(new NpgsqlParameter { Value = after });
        command.Parameters.Add(new NpgsqlParameter { Value = limit });
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var page = new List<AppAllowlist>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            page.Add(new AppAllowlist(reader.GetGuid(0), reader.GetFieldValue<string[]>(1)));
        }

        return page;
    }
}

/// <summary>
/// Republishes every target app's allowlist to the egress proxy keys every <see cref="Interval"/> (ADR 0044). This is
/// the fallback for a publish that failed after the database commit (Redis down, failover, flushed keys): live
/// sessions then pick up the narrowed list within one pass, because the proxy helper prefers the app key over the
/// session's snapshot and Squid caches helper answers for a few seconds only. Each pass also refreshes the app keys'
/// TTL. A failing pass is logged and retried on the next tick.
/// </summary>
internal sealed partial class AppEgressReconciler(IAppAllowlistSource source, IEgressAllowlistStore store, TimeProvider clock,
    ILogger<AppEgressReconciler> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    public const int PageSize = 500;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, clock);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException || AppEgressSync.IsTransient(ex))
            {
                LogFailed(logger, ex.GetType().Name);
            }
        }
    }

    /// <summary>One pass over all apps; returns how many allowlists were published.</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        var published = 0;
        var after = Guid.Empty;
        while (true)
        {
            var page = await source.PageAsync(after, PageSize, ct).ConfigureAwait(false);
            foreach (var app in page)
            {
                await store.PublishAppAsync(app.AppId, app.UrlAllowlist, ct).ConfigureAwait(false);
                published++;
            }

            if (page.Count < PageSize)
            {
                return published;
            }

            after = page[^1].AppId;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Egress allowlist reconcile pass failed ({Error}); retrying next pass.")]
    private static partial void LogFailed(ILogger logger, string error);
}
