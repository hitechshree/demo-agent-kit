using System.Xml.Linq;
using DemoAgent.Shared.Secrets;
using Microsoft.AspNetCore.DataProtection.Repositories;

namespace DemoAgent.Meetings.Security;

/// <summary>
/// The Data Protection key ring in <see cref="ISecretStore"/> (one secret, one entry per key; ADR 0024), so the keys
/// that decrypt meeting URLs live in the vault, not on a container's disk. The interface is synchronous; it is called
/// when the key ring is loaded or a key is created (rarely), so blocking on the store is acceptable here.
/// </summary>
public sealed class SecretStoreXmlRepository(ISecretStore store, string secretRef = SecretStoreXmlRepository.DefaultRef)
    : IXmlRepository
{
    public const string DefaultRef = "internal/meetings/data_protection_keys";

    private readonly Lock _gate = new();

    public IReadOnlyCollection<XElement> GetAllElements()
    {
        var entries = store.GetAsync(secretRef, CancellationToken.None).GetAwaiter().GetResult();
        return entries is null ? [] : entries.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => XElement.Parse(e.Value)).ToList();
    }

    public void StoreElement(XElement element, string friendlyName)
    {
        ArgumentNullException.ThrowIfNull(element);
        lock (_gate)
        {
            // Re-read right before writing so keys created by another replica are kept.
            var current = store.GetAsync(secretRef, CancellationToken.None).GetAwaiter().GetResult();
            var next = current is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(current, StringComparer.Ordinal);
            var name = string.IsNullOrWhiteSpace(friendlyName) ? Guid.NewGuid().ToString() : friendlyName;
            next[name] = element.ToString(SaveOptions.DisableFormatting);
            store.SetAsync(secretRef, next, CancellationToken.None).GetAwaiter().GetResult();
        }
    }
}
