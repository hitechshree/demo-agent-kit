namespace DemoAgent.Core.Api.Data;

/// <summary>
/// Creates the monthly <c>core.session_events</c> partitions ahead of time through
/// <c>core.ensure_session_event_partitions</c>, as demoagent_ops.
/// </summary>
public sealed class SessionEventPartitions(OpsDataSource ops)
{
    /// <summary>Partitions exist for the current month and this many months ahead (02-database.md section 3).</summary>
    public const int MonthsAhead = 2;

    /// <summary>Returns the number of partitions created (0 when all exist).</summary>
    public async Task<int> EnsureAsync(CancellationToken ct)
    {
        var command = ops.CreateCommand("SELECT core.ensure_session_event_partitions(@months)");
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue("months", MonthsAhead);
            var created = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return Convert.ToInt32(created, System.Globalization.CultureInfo.InvariantCulture);
        }
    }
}
