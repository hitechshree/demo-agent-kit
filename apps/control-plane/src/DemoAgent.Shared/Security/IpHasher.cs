using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace DemoAgent.Shared.Security;

/// <summary>
/// HMAC-SHA256 of a client address with IP_HASH_KEY: groups abuse by address without storing it, and cannot be
/// reversed by enumerating the IPv4 space. IPv6 is grouped by its /64 prefix (one subscriber or host usually owns a
/// whole /64, so per-address keys would be trivially rotated) and IPv4-mapped IPv6 as IPv4. Without a key nothing
/// is stored.
/// </summary>
public sealed class IpHasher(string? key)
{
    private const int Ipv6PrefixBytes = 8;
    private readonly byte[]? _key = string.IsNullOrEmpty(key) ? null : Encoding.UTF8.GetBytes(key);

    public string? Hash(IPAddress? address) =>
        _key is null || address is null
            ? null
            : Convert.ToHexStringLower(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(Group(address))))[..32];

    /// <summary>The text that is hashed: the IPv4 address, or the IPv6 /64 prefix.</summary>
    public static string Group(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return address.ToString();
        }

        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, Ipv6PrefixBytes, bytes.Length - Ipv6PrefixBytes);
        return new IPAddress(bytes).ToString() + "/64";
    }
}
