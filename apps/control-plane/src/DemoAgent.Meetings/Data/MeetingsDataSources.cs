using Npgsql;

namespace DemoAgent.Meetings.Data;

/// <summary>The two connection pools: the app role (RLS) for EF, the ops role (BYPASSRLS) for <see cref="OpsStore"/>.</summary>
public sealed class MeetingsDataSources(NpgsqlDataSource app, NpgsqlDataSource ops) : IAsyncDisposable
{
    public NpgsqlDataSource App { get; } = app;

    public NpgsqlDataSource Ops { get; } = ops;

    public async ValueTask DisposeAsync()
    {
        await App.DisposeAsync().ConfigureAwait(false);
        await Ops.DisposeAsync().ConfigureAwait(false);
    }
}
