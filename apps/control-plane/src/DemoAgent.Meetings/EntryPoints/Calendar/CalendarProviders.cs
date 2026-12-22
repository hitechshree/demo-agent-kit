using DemoAgent.Meetings.Api;

namespace DemoAgent.Meetings.EntryPoints.Calendar;

/// <summary>The registered calendar providers by name (<c>google</c>, <c>outlook</c>).</summary>
public sealed class CalendarProviders(IEnumerable<ICalendarProvider> providers)
{
    private readonly Dictionary<string, ICalendarProvider> _byName =
        providers.ToDictionary(p => p.Name, StringComparer.Ordinal);

    public IReadOnlyDictionary<string, bool> Availability => _byName.ToDictionary(p => p.Key, p => p.Value.IsConfigured, StringComparer.Ordinal);

    public ICalendarProvider Get(string? name) =>
        name is not null && _byName.TryGetValue(name, out var provider)
            ? provider
            : throw MeetingsException.Validation("provider", "provider must be google or outlook.");

    /// <summary>The provider, which must have an OAuth client on this deployment.</summary>
    public ICalendarProvider Configured(string? name)
    {
        var provider = Get(name);
        return provider.IsConfigured
            ? provider
            : throw MeetingsException.Validation("provider", $"The {provider.Name} calendar is not configured on this deployment.");
    }
}
