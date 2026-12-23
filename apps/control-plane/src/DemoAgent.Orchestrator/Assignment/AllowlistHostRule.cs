using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace DemoAgent.Orchestrator.Assignment;

/// <summary>
/// Host part of a <c>url_allowlist</c> glob (review M1). A wildcard is allowed only as the whole leftmost label
/// above a registrable domain (<c>*.acme.com</c>, <c>*.acme.co.uk</c>); <c>*</c>, <c>*.com</c>, <c>*.co.uk</c>,
/// <c>a*.acme.com</c>, <c>*-x.acme.com</c> and <c>a.*.acme.com</c> are rejected. IP literals never take a
/// wildcard; IDN hosts are checked in punycode. Mirror of <c>wildcard_host_ok</c> in
/// infra/egress-proxy/egress_allowlist.py, which ignores the same globs at the proxy.
/// </summary>
public static partial class AllowlistHostRule
{
    /// <summary>Second-level labels that are public suffixes under a two-letter country code (co.uk, com.au).</summary>
    public static readonly IReadOnlySet<string> SecondLevelSuffixes = new HashSet<string>(StringComparer.Ordinal)
    {
        "ac", "co", "com", "edu", "gov", "govt", "ltd", "ne", "net", "nic", "or", "org", "plc", "sch",
    };

    private static readonly IdnMapping Idn = new();

    /// <summary>True when the glob's host is usable and no broader than one label under a registrable domain.</summary>
    public static bool IsAllowed(string glob)
    {
        var match = HostPart().Match(glob.Trim());
        if (!match.Success)
        {
            return false;
        }

        var host = AsciiHost(match.Groups["host"].Value);
        return host is not null && WildcardHostOk(host);
    }

    /// <summary>Same rule as the proxy helper, on a lower-case punycode host.</summary>
    public static bool WildcardHostOk(string host)
    {
        if (!host.Contains('*', StringComparison.Ordinal))
        {
            return true;
        }

        var labels = host.Split('.');
        var fixedLabels = labels[1..];
        if (labels[0] != "*" || fixedLabels.Any(l => l.Length == 0 || l.Contains('*', StringComparison.Ordinal)))
        {
            return false;
        }

        var countrySuffix = fixedLabels.Length >= 2
            && fixedLabels[^1].Length == 2
            && SecondLevelSuffixes.Contains(fixedLabels[^2]);
        return fixedLabels.Length >= (countrySuffix ? 3 : 2);
    }

    private static string? AsciiHost(string raw)
    {
        var host = raw.Trim().ToLowerInvariant().TrimEnd('.');
        if (IPAddress.TryParse(host.Trim('[', ']'), out var address))
        {
            return address.ToString();
        }

        var labels = new List<string>();
        foreach (var label in host.Split('.'))
        {
            if (label.All(char.IsAscii))
            {
                labels.Add(label);
                continue;
            }

            if (label.Contains('*', StringComparison.Ordinal))
            {
                return null; // a wildcard inside an IDN label cannot be compared in punycode
            }

            try
            {
                labels.Add(Idn.GetAscii(label));
            }
            catch (ArgumentException)
            {
                return null;
            }
        }

        var ascii = string.Join('.', labels);
        return ascii.Length > 0 && HostChars().IsMatch(ascii) ? ascii : null;
    }

    [GeneratedRegex(@"^(?:(?:\*|https?)://)?(?<host>\[[0-9a-fA-F:.]+\]|[^/?#:]+)(?::[^/?#]*)?")]
    private static partial Regex HostPart();

    [GeneratedRegex("^[a-z0-9*.\\-_:]+$")]
    private static partial Regex HostChars();
}
