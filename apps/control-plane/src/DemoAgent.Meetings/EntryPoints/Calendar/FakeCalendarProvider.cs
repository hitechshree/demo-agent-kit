using System.Collections.Concurrent;
using Microsoft.AspNetCore.WebUtilities;

namespace DemoAgent.Meetings.EntryPoints.Calendar;

/// <summary>
/// In-memory calendar provider for tests (hard rule 11): codes exchange for tokens, events are set by the test, and
/// failures can be injected. Never registered by default.
/// </summary>
public sealed class FakeCalendarProvider(string name, TimeProvider clock) : ICalendarProvider
{
    public const string ValidCode = "fake-code";
    public static readonly Uri AuthorizeEndpoint = new("https://calendar.fake.test/authorize");

    private readonly ConcurrentQueue<string> _accessTokensSeen = new();

    public string Name => name;

    public bool IsConfigured { get; set; } = true;

    /// <summary>Events returned by <see cref="ListEventsAsync"/>.</summary>
    public IReadOnlyList<CalendarEventInfo> Events { get; set; } = [];

    /// <summary>Thrown by every token and list call when set.</summary>
    public CalendarProviderException? Failure { get; set; }

    /// <summary>Lifetime of issued access tokens.</summary>
    public TimeSpan TokenLifetime { get; set; } = TimeSpan.FromHours(1);

    public int Refreshes { get; private set; }

    public IReadOnlyCollection<string> AccessTokensSeen => _accessTokensSeen;

    public Uri AuthorizationUrl(string state, Uri redirectUri)
    {
        ArgumentNullException.ThrowIfNull(redirectUri);
        return new Uri(QueryHelpers.AddQueryString(AuthorizeEndpoint.AbsoluteUri,
            new Dictionary<string, string?> { ["redirect_uri"] = redirectUri.AbsoluteUri, ["state"] = state }));
    }

    public Task<CalendarTokens> ExchangeCodeAsync(string code, Uri redirectUri, CancellationToken ct)
    {
        ThrowIfFailing();
        return code == ValidCode
            ? Task.FromResult(Issue("refresh-1"))
            : throw new CalendarProviderException("invalid_grant", revoked: true);
    }

    public Task<CalendarTokens> RefreshAsync(string refreshToken, CancellationToken ct)
    {
        ThrowIfFailing();
        Refreshes++;
        return Task.FromResult(Issue(refreshToken));
    }

    public Task<IReadOnlyList<CalendarEventInfo>> ListEventsAsync(string accessToken, DateTimeOffset from, DateTimeOffset to,
        CancellationToken ct)
    {
        ThrowIfFailing();
        _accessTokensSeen.Enqueue(accessToken);
        return Task.FromResult<IReadOnlyList<CalendarEventInfo>>([.. Events.Where(e => e.Start >= from && e.Start < to)]);
    }

    private CalendarTokens Issue(string refresh) =>
        new("access-" + Guid.NewGuid().ToString("N"), refresh, clock.GetUtcNow() + TokenLifetime);

    private void ThrowIfFailing()
    {
        if (Failure is { } failure)
        {
            throw failure;
        }
    }
}
