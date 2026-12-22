namespace DemoAgent.Integrations.Crm;

/// <summary>
/// Vendor hosts returned at install time (Salesforce instance URL, Zoho API domain and accounts server) are only used
/// when they are https on the vendor's own domains, so a forged token response or callback cannot point our calls
/// (with the tenant's tokens) at another host.
/// </summary>
public static class CrmHosts
{
    private static readonly string[] ZohoRegions = ["com", "eu", "in", "com.au", "jp", "com.cn", "sa", "ca", "uk"];

    public static Uri SalesforceInstance(string? url) =>
        Https(url, h => h.EndsWith(".salesforce.com", StringComparison.Ordinal) || h.EndsWith(".force.com", StringComparison.Ordinal)
                        || h.EndsWith(".salesforce.mil", StringComparison.Ordinal), "Salesforce instance URL");

    public static Uri ZohoApiDomain(string? url) =>
        Https(url, h => ZohoRegions.Any(r => h == "www.zohoapis." + r || h == "zohoapis." + r), "Zoho API domain");

    public static Uri ZohoAccountsServer(string? url) =>
        Https(url, h => ZohoRegions.Any(r => h == "accounts.zoho." + r), "Zoho accounts server");

    public static bool IsZohoAccountsServer(string? url)
    {
        try
        {
            ZohoAccountsServer(url);
            return true;
        }
        catch (CrmException)
        {
            return false;
        }
    }

    /// <summary><c>https://{domain}.myfreshworks.com/crm/sales/</c> for a Freshsales bundle alias like <c>acme</c>.</summary>
    public static Uri FreshsalesBase(string? domain)
    {
        if (string.IsNullOrEmpty(domain) || domain.Length > 63 || !domain.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-')
            || domain.StartsWith('-') || domain.EndsWith('-'))
        {
            throw new CrmException(CrmFailure.Permanent, "Freshsales domain is not a valid bundle alias");
        }

        return new Uri($"https://{domain}.myfreshworks.com/crm/sales/");
    }

    private static Uri Https(string? url, Func<string, bool> hostAllowed, string what)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort
            || !string.IsNullOrEmpty(uri.UserInfo) || !hostAllowed(uri.IdnHost.ToLowerInvariant()))
        {
            throw new CrmException(CrmFailure.Permanent, what + " is not an allowed vendor host");
        }

        return new Uri(uri.GetLeftPart(UriPartial.Authority));
    }
}
