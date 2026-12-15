using System.Net;
using System.Net.Sockets;

namespace DemoAgent.Shared.Security;

/// <summary>
/// Whether an IP address is publicly routable, for SSRF guards that check the resolved address at connect time
/// (outbound webhooks, ADR 0026). Rejects loopback, private, CGNAT, link-local (cloud metadata 169.254.169.254),
/// unique-local (fd00:ec2::254), documentation, benchmarking, multicast, reserved and unspecified ranges, and the
/// IPv4 address embedded in IPv4-mapped, NAT64 and 6to4 IPv6 addresses.
/// </summary>
public static class NetworkAddresses
{
    private static readonly (byte[] Prefix, int Bits)[] BlockedV4 =
    [
        ([0, 0, 0, 0], 8), ([10, 0, 0, 0], 8), ([100, 64, 0, 0], 10), ([127, 0, 0, 0], 8), ([169, 254, 0, 0], 16),
        ([172, 16, 0, 0], 12), ([192, 0, 0, 0], 24), ([192, 0, 2, 0], 24), ([192, 88, 99, 0], 24), ([192, 168, 0, 0], 16),
        ([198, 18, 0, 0], 15), ([198, 51, 100, 0], 24), ([203, 0, 113, 0], 24), ([224, 0, 0, 0], 4), ([240, 0, 0, 0], 4),
    ];

    private static readonly (byte[] Prefix, int Bits)[] BlockedV6 =
    [
        (new byte[16], 128), // ::
        ([0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1], 128), // ::1
        ([0x01, 0x00, 0, 0, 0, 0, 0, 0], 64), // 100::/64 discard
        ([0x20, 0x01, 0x0d, 0xb8], 32), // documentation
        ([0x20, 0x01, 0x00, 0x00], 23), // IETF protocol assignments (incl. Teredo 2001::/32)
        ([0xfc], 7), // unique local
        ([0xfe, 0x80], 10), // link local
        ([0xfe, 0xc0], 10), // site local (deprecated)
        ([0xff], 8), // multicast
    ];

    public static bool IsPublic(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return !Matches(address.GetAddressBytes(), BlockedV4);
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return false;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            return IsPublic(address.MapToIPv4());
        }

        var bytes = address.GetAddressBytes();
        if (Embedded(bytes) is { } embedded)
        {
            return IsPublic(embedded);
        }

        // IPv4-compatible (::a.b.c.d, deprecated): treat as the IPv4 address.
        if (bytes.AsSpan(0, 12).IndexOfAnyExcept((byte)0) < 0)
        {
            return IsPublic(new IPAddress(bytes[12..]));
        }

        return !Matches(bytes, BlockedV6);
    }

    /// <summary>The IPv4 address inside NAT64 (64:ff9b::/96, 64:ff9b:1::/48) and 6to4 (2002::/16) addresses.</summary>
    private static IPAddress? Embedded(byte[] b)
    {
        if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b)
        {
            return new IPAddress(b[12..]);
        }

        if (b[0] == 0x20 && b[1] == 0x02)
        {
            return new IPAddress(b[2..6]);
        }

        return null;
    }

    private static bool Matches(byte[] address, (byte[] Prefix, int Bits)[] ranges)
    {
        foreach (var (prefix, bits) in ranges)
        {
            var full = bits / 8;
            var rest = bits % 8;
            var padded = new byte[address.Length];
            prefix.CopyTo(padded, 0);
            if (!address.AsSpan(0, full).SequenceEqual(padded.AsSpan(0, full)))
            {
                continue;
            }

            if (rest == 0)
            {
                return true;
            }

            var mask = (byte)(0xff << (8 - rest));
            if ((address[full] & mask) == (padded[full] & mask))
            {
                return true;
            }
        }

        return false;
    }
}
