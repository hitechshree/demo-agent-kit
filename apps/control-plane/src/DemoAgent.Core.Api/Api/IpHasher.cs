using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace DemoAgent.Core.Api.Api;

/// <summary>
/// HMAC-SHA256 of a client address with IP_HASH_KEY: groups abuse by address without storing it, and cannot be
/// reversed by enumerating the IPv4 space. Without a key nothing is stored.
/// </summary>
public sealed class IpHasher(string? key)
{
    private readonly byte[]? _key = string.IsNullOrEmpty(key) ? null : Encoding.UTF8.GetBytes(key);

    public string? Hash(IPAddress? address) =>
        _key is null || address is null
            ? null
            : Convert.ToHexStringLower(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(address.ToString())))[..32];
}
