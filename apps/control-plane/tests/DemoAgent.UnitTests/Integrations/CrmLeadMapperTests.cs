extern alias integrations;

using integrations::DemoAgent.Integrations.Crm;
using integrations::DemoAgent.Integrations.Data;

namespace DemoAgent.UnitTests.Integrations;

public sealed class CrmLeadMapperTests
{
    private static readonly Uri Link = new("https://console.demo.test/sessions/abc");

    private static LeadSource Source(string? email = "priya@acme.com", string? name = "Priya Raman Iyer", string? next = "Pricing call") =>
        new(Guid.CreateVersion7(), Guid.CreateVersion7(), email, name, " Acme ", "CFO", "hot", "  Wants sales reports.  ", next, "{}");

    [Theory]
    [InlineData("Priya Raman Iyer", "Priya", "Raman Iyer")]
    [InlineData("Cher", "Cher", null)]
    [InlineData("  ", null, null)]
    [InlineData(null, null, null)]
    public void Name_splits_on_first_space(string? name, string? first, string? last) =>
        Assert.Equal((first, last), CrmLeadMapper.SplitName(name));

    [Theory]
    [InlineData("a@Acme.com", "acme.com")]
    [InlineData("a@gmail.com", null)]
    [InlineData("a@outlook.com", null)]
    public void Company_domain_skips_free_mail(string email, string? domain) => Assert.Equal(domain, CrmLeadMapper.CompanyDomain(email));

    [Fact]
    public void Maps_the_brief_to_a_lead()
    {
        var lead = CrmLeadMapper.Map(Source(), Link, DateTimeOffset.UnixEpoch)!;
        Assert.Equal("priya@acme.com", lead.Email);
        Assert.Equal("Priya", lead.FirstName);
        Assert.Equal("Raman Iyer", lead.LastName);
        Assert.Equal("Acme", lead.Company);
        Assert.Equal("acme.com", lead.CompanyDomain);
        Assert.Equal("hot", lead.LeadScore);
        Assert.Equal("AI demo", lead.NoteTitle);
        Assert.Contains("Wants sales reports.", lead.NoteBody, StringComparison.Ordinal);
        Assert.Contains("Next step: Pricing call", lead.NoteBody, StringComparison.Ordinal);
        Assert.EndsWith(Link.AbsoluteUri, lead.NoteBody, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-an-email")]
    [InlineData("Priya <priya@acme.com>")]
    public void No_usable_email_means_no_lead(string? email) => Assert.Null(CrmLeadMapper.Map(Source(email), Link, DateTimeOffset.UnixEpoch));

    [Fact]
    public void Long_next_step_is_cut_and_missing_one_is_left_out()
    {
        var lead = CrmLeadMapper.Map(Source(next: new string('x', 400)), Link, DateTimeOffset.UnixEpoch)!;
        Assert.Equal(CrmFields.NextStepMaxLength, lead.NextStep!.Length);
        var none = CrmLeadMapper.Map(Source(next: null), Link, DateTimeOffset.UnixEpoch)!;
        Assert.DoesNotContain("Next step", none.NoteBody, StringComparison.Ordinal);
    }
}
