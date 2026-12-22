using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace DemoAgent.Integrations.Crm;

/// <summary>
/// In-memory CRM for local runs and tests (hard rule 11), one per CRM type. Contacts are keyed by email (upsert),
/// each sync adds a note. <see cref="FailNext"/> scripts failures for retry tests.
/// </summary>
public sealed class FakeCrmConnector(string type) : ICrmConnector
{
    private readonly ConcurrentDictionary<string, CrmLead> _contacts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<CrmFailure> _failures = new();
    private readonly ConcurrentQueue<string> _notes = new();
    private int _fieldCalls;

    public string Type => type;

    public IReadOnlyDictionary<string, CrmLead> Contacts => _contacts;

    public IReadOnlyCollection<string> Notes => _notes;

    public int FieldCalls => _fieldCalls;

    /// <summary>The access tokens seen, to check refreshes.</summary>
    public ConcurrentQueue<string> Tokens { get; } = new();

    /// <summary>The next calls fail with these kinds, in order.</summary>
    public void FailNext(params CrmFailure[] failures)
    {
        ArgumentNullException.ThrowIfNull(failures);
        foreach (var failure in failures)
        {
            _failures.Enqueue(failure);
        }
    }

    public Task<JsonObject> EnsureFieldsAsync(CrmConnection connection, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        Interlocked.Increment(ref _fieldCalls);
        ThrowIfScripted();
        return Task.FromResult(new JsonObject { [CrmFields.FieldsReady] = true });
    }

    public Task<CrmUpsertResult> UpsertLeadAsync(CrmConnection connection, CrmLead lead, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(lead);
        Tokens.Enqueue(connection.AccessToken);
        ThrowIfScripted();
        _contacts[lead.Email] = lead;
        _notes.Enqueue(lead.NoteBody);
        var id = "fake-" + type + "-" + (Math.Abs(StringComparer.OrdinalIgnoreCase.GetHashCode(lead.Email)) % 1_000_000);
        return Task.FromResult(new CrmUpsertResult(id, "note-" + _notes.Count));
    }

    private void ThrowIfScripted()
    {
        if (_failures.TryDequeue(out var failure))
        {
            throw new CrmException(failure, $"fake {type}: scripted {failure} failure", failure == CrmFailure.Auth ? 401 : 503);
        }
    }
}
