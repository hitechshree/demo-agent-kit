extern alias integrations;

using System.Net;
using DemoAgent.Shared.Integrations;
using DemoAgent.Shared.Security;
using integrations::DemoAgent.Integrations;

namespace DemoAgent.UnitTests.Integrations;

public sealed class SharedIntegrationHelpersTests
{
    [Theory]
    [InlineData("93.184.216.34", true)]
    [InlineData("8.8.8.8", true)]
    [InlineData("2606:4700::1111", true)]
    [InlineData("10.1.2.3", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("::1", false)]
    [InlineData("::", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fd00:ec2::254", false)]
    [InlineData("::ffff:10.0.0.1", false)]
    [InlineData("::ffff:93.184.216.34", true)]
    [InlineData("64:ff9b::a9fe:a9fe", false)]
    [InlineData("2002:0a00:0001::1", false)]
    [InlineData("2001:db8::1", false)]
    public void Public_addresses(string address, bool expected) => Assert.Equal(expected, NetworkAddresses.IsPublic(IPAddress.Parse(address)));

    [Theory]
    [InlineData("hubspot_meetings", "https://meetings.hubspot.com/priya", true)]
    [InlineData("hubspot_meetings", "https://meetings-eu1.hubspot.com/priya/demo", true)]
    [InlineData("hubspot_meetings", "https://meetings.hubspot.com/", false)]
    [InlineData("hubspot_meetings", "https://evil.com/meetings.hubspot.com", false)]
    [InlineData("hubspot_meetings", "http://meetings.hubspot.com/priya", false)]
    [InlineData("calendly", "https://calendly.com/acme/30min", true)]
    [InlineData("calendly", "https://calendly.com.evil.io/acme", false)]
    [InlineData("google_calendar", "https://calendar.app.google/AbC123", true)]
    [InlineData("google_calendar", "https://calendar.google.com/calendar/appointments/schedules/AcZ", true)]
    [InlineData("google_calendar", "https://calendar.google.com/calendar/u/0/r", false)]
    [InlineData("link", "https://acme.com/book", true)]
    [InlineData("link", "javascript:alert(1)", false)]
    [InlineData("calendly", null, false)]
    [InlineData("other", "https://calendly.com/a", false)]
    public void Booking_links(string provider, string? url, bool expected) => Assert.Equal(expected, BookingProviders.IsValidLink(provider, url));

    private static IntegrationsOptions Options() => new()
    {
        AppConnection = "Host=a", OpsConnection = "Host=b", RabbitMqUrl = "amqp://r", CrmConnectors = "live",
        PublicBaseUrl = "https://api.acme.test", AdminConsoleUrl = "https://console.acme.test",
    };

    [Fact]
    public void Settings_valid_for_production() => IntegrationsSetup.RequireSettings(Options(), developmentLike: false);

    [Fact]
    public void Settings_rejected()
    {
        Assert.Throws<InvalidOperationException>(() => IntegrationsSetup.RequireSettings(new IntegrationsOptions(), true));
        var noRabbit = Options();
        noRabbit.RabbitMqUrl = null;
        Assert.Throws<InvalidOperationException>(() => IntegrationsSetup.RequireSettings(noRabbit, false));
        IntegrationsSetup.RequireSettings(noRabbit, true);
        var fake = Options();
        fake.CrmConnectors = "fake";
        Assert.Throws<InvalidOperationException>(() => IntegrationsSetup.RequireSettings(fake, false));
        IntegrationsSetup.RequireSettings(fake, true);
        var bogus = Options();
        bogus.CrmConnectors = "maybe";
        Assert.Throws<InvalidOperationException>(() => IntegrationsSetup.RequireSettings(bogus, true));
        var http = Options();
        http.AdminConsoleUrl = "http://console.acme.test";
        Assert.Throws<InvalidOperationException>(() => IntegrationsSetup.RequireSettings(http, false));
        var zoho = Options();
        zoho.ZohoAccountsUrl = "https://accounts.evil.io";
        Assert.Throws<InvalidOperationException>(() => IntegrationsSetup.RequireSettings(zoho, true));
    }
}
