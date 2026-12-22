namespace DemoAgent.Shared.Storage;

/// <summary>Key and prefix rules shared by every <see cref="IObjectStore"/> and the key layout of session artefacts.</summary>
public static class ObjectKeys
{
    public const int MaxKeyLength = 500;

    /// <summary>Rejects empty, absolute, traversing or backslashed keys.</summary>
    public static string RequireKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > MaxKeyLength || key.StartsWith('/')
            || key.Contains("..", StringComparison.Ordinal) || key.Contains('\\', StringComparison.Ordinal)
            || key.Contains(':', StringComparison.Ordinal))
        {
            throw new ArgumentException("Object key must be a relative path inside the store.", nameof(key));
        }

        return key;
    }

    /// <summary>A prefix is a folder: a valid key ending in <c>/</c>, so a bare or partial prefix can never match the whole bucket.</summary>
    public static string RequirePrefix(string prefix)
    {
        RequireKey(prefix);
        if (!prefix.EndsWith('/') || prefix.Length < 2)
        {
            throw new ArgumentException("Object prefix must be a folder ending in '/'.", nameof(prefix));
        }

        return prefix;
    }

    /// <summary><c>tenants/&lt;tenant&gt;/sessions/</c>: every session folder of one tenant.</summary>
    public static string TenantSessions(Guid tenantId) => $"tenants/{tenantId:D}/sessions/";

    /// <summary><c>tenants/&lt;tenant&gt;/sessions/&lt;session&gt;/</c>: recordings, transcripts, action logs, screenshots.</summary>
    public static string SessionFolder(Guid tenantId, Guid sessionId) => $"{TenantSessions(tenantId)}{sessionId:D}/";

    /// <summary>The session id of a key inside <see cref="TenantSessions"/>, or null for anything else.</summary>
    public static Guid? SessionIdOf(string key, Guid tenantId)
    {
        ArgumentNullException.ThrowIfNull(key);
        var root = TenantSessions(tenantId);
        if (!key.StartsWith(root, StringComparison.Ordinal))
        {
            return null;
        }

        var rest = key.AsSpan(root.Length);
        var slash = rest.IndexOf('/');
        return slash > 0 && Guid.TryParseExact(rest[..slash], "D", out var id) ? id : null;
    }
}
