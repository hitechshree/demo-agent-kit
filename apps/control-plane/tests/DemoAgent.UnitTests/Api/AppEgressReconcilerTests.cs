using DemoAgent.Core.Api.Services;
using DemoAgent.Shared.Egress;
using Microsoft.Extensions.Logging.Abstractions;

namespace DemoAgent.UnitTests.Api;

/// <summary>The reconcile pass republishes every app's allowlist, repairing a publish that failed (ADR 0044).</summary>
public sealed class AppEgressReconcilerTests
{
    private sealed class PagedSource(IReadOnlyList<AppAllowlist> apps) : IAppAllowlistSource
    {
        public List<Guid> Afters { get; } = [];

        public Task<IReadOnlyList<AppAllowlist>> PageAsync(Guid after, int limit, CancellationToken ct)
        {
            Afters.Add(after);
            IReadOnlyList<AppAllowlist> page = apps.Where(a => a.AppId.CompareTo(after) > 0).OrderBy(a => a.AppId).Take(limit).ToList();
            return Task.FromResult(page);
        }
    }

    private sealed class RecordingStore(Exception? failure = null) : IEgressAllowlistStore
    {
        public Dictionary<Guid, IReadOnlyList<string>> Published { get; } = [];

        public Task GrantSessionAsync(Guid sessionId, Guid appId, IReadOnlyList<string> urlAllowlist, string proxyToken, int maxMinutes,
            CancellationToken ct) => throw new NotSupportedException();

        public Task RevokeSessionAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();

        public Task PublishAppAsync(Guid appId, IReadOnlyList<string> urlAllowlist, CancellationToken ct)
        {
            if (failure is not null)
            {
                throw failure;
            }

            Published[appId] = urlAllowlist;
            return Task.CompletedTask;
        }
    }

    private static AppEgressReconciler Reconciler(IAppAllowlistSource source, IEgressAllowlistStore store) =>
        new(source, store, TimeProvider.System, NullLogger<AppEgressReconciler>.Instance);

    private static AppAllowlist App(string glob) => new(Guid.CreateVersion7(), [glob]);

    [Fact]
    public async Task Republishes_every_app_allowlist_across_pages()
    {
        var apps = Enumerable.Range(0, AppEgressReconciler.PageSize + 3).Select(i => App($"https://a{i}.test/**")).ToList();
        var source = new PagedSource(apps);
        var store = new RecordingStore();

        var published = await Reconciler(source, store).RunOnceAsync(default);

        Assert.Equal(apps.Count, published);
        Assert.Equal(apps.Count, store.Published.Count);
        Assert.All(apps, a => Assert.Equal(a.UrlAllowlist, store.Published[a.AppId]));
        Assert.Equal(2, source.Afters.Count);
        Assert.Equal(Guid.Empty, source.Afters[0]);
    }

    [Fact]
    public async Task A_narrowed_allowlist_replaces_the_stale_one()
    {
        var app = App("https://narrow.acme.test/**");
        var store = new RecordingStore();
        store.Published[app.AppId] = ["https://*.acme.test/**"];

        await Reconciler(new PagedSource([app]), store).RunOnceAsync(default);

        Assert.Equal(["https://narrow.acme.test/**"], store.Published[app.AppId]);
    }

    [Fact]
    public async Task No_apps_publishes_nothing()
    {
        var store = new RecordingStore();
        Assert.Equal(0, await Reconciler(new PagedSource([]), store).RunOnceAsync(default));
        Assert.Empty(store.Published);
    }

    [Fact]
    public async Task A_redis_failure_surfaces_from_the_pass_so_the_next_tick_retries()
    {
        var store = new RecordingStore(new TimeoutException("redis"));
        await Assert.ThrowsAsync<TimeoutException>(() => Reconciler(new PagedSource([App("https://a.test/**")]), store).RunOnceAsync(default));
    }

    [Fact]
    public void Page_query_is_parameterised_and_keyset_ordered()
    {
        Assert.Contains("WHERE id > $1 ORDER BY id LIMIT $2", OpsAppAllowlistSource.PageSql, StringComparison.Ordinal);
    }
}
