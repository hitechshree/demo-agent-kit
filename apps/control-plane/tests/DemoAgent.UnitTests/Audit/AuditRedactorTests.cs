using System.Text.Json;
using System.Text.Json.Nodes;
using DemoAgent.Core.Api.Audit;

namespace DemoAgent.UnitTests.Audit;

public sealed class AuditRedactorTests
{
    [Theory]
    [InlineData("Password")]
    [InlineData("api_key")]
    [InlineData("apiKey")]
    [InlineData("CredentialRef")]
    [InlineData("SecretRef")]
    [InlineData("TokenHash")]
    [InlineData("client-secret")]
    [InlineData("WidgetKey")]
    [InlineData("meeting_url_enc")]
    [InlineData("Authorization")]
    [InlineData("PrivateKey")]
    public void Secret_looking_names_are_recognised(string name) => Assert.True(AuditRedactor.IsSecretName(name));

    [Theory]
    [InlineData("Name")]
    [InlineData("PageKey")]
    [InlineData("Key")]
    [InlineData("BaseUrl")]
    [InlineData("UrlAllowlist")]
    [InlineData("Priority")]
    public void Ordinary_names_are_kept(string name) => Assert.False(AuditRedactor.IsSecretName(name));

    [Fact]
    public void Secret_field_values_are_replaced()
    {
        Assert.Equal(AuditRedactor.Redacted, AuditRedactor.Value("CredentialRef", "tenant/a/app/b/login")!.GetValue<string>());
        Assert.Null(AuditRedactor.Value("CredentialRef", null));
    }

    [Fact]
    public void Urls_lose_user_info_query_and_fragment()
    {
        Assert.Equal("https://app.test/reset?" + AuditRedactor.Redacted, AuditRedactor.Text("https://user:pw@app.test/reset?token=abc#x"));
        Assert.Equal("https://app.test/a/b", AuditRedactor.Text("https://app.test/a/b"));
        Assert.Equal("not a url", AuditRedactor.Text("not a url"));
        Assert.Equal("ftp://x.test/?a=1", AuditRedactor.Text("ftp://x.test/?a=1"));
    }

    [Fact]
    public void Emails_and_phones_are_masked_and_long_text_is_cut()
    {
        Assert.Equal("Reach j***@acme.com", AuditRedactor.Text("Reach jane@acme.com"));
        Assert.DoesNotContain("98765", AuditRedactor.Text("+91 98765 43210"), StringComparison.Ordinal);
        var cut = AuditRedactor.Text(new string('a', 1000));
        Assert.Equal(AuditRedactor.MaxStringLength + 3, cut.Length);
    }

    [Fact]
    public void Json_documents_are_scrubbed_by_key_at_any_depth()
    {
        using var doc = JsonDocument.Parse("""
            {"api_key":"SECRET1","nested":{"client_secret":"SECRET2","list":[{"token":"SECRET3","label":"ok"}]},
             "email":"jane@acme.com","count":3,"flag":true,"none":null}
            """);
        var node = AuditRedactor.Value("Config", doc)!;
        var text = node.ToJsonString();
        Assert.DoesNotContain("SECRET", text, StringComparison.Ordinal);
        Assert.Contains("j***@acme.com", text, StringComparison.Ordinal);
        Assert.Equal(3, node["count"]!.GetValue<int>());
        Assert.True(node["flag"]!.GetValue<bool>());
        Assert.Equal("ok", node["nested"]!["list"]![0]!["label"]!.GetValue<string>());
    }

    [Fact]
    public void Deep_json_and_long_arrays_are_bounded()
    {
        var deep = "1";
        for (var i = 0; i < 20; i++)
        {
            deep = "[" + deep + "]";
        }

        Assert.Contains("...", AuditRedactor.Value("Steps", JsonDocument.Parse(deep))!.ToJsonString(), StringComparison.Ordinal);
        var many = Enumerable.Range(0, 200).Select(i => "item" + i).ToArray();
        Assert.Equal(AuditRedactor.MaxItems, ((JsonArray)AuditRedactor.Value("TalkingPoints", many)!).Count);
    }

    [Fact]
    public void Scalars_become_json_values()
    {
        var id = Guid.CreateVersion7();
        var at = new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);
        Assert.Equal(id, AuditRedactor.Value("AppId", id)!.GetValue<Guid>());
        Assert.Equal(at.ToString("O"), AuditRedactor.Value("PublishedAt", at)!.GetValue<string>());
        Assert.Equal(5m, AuditRedactor.Value("Priority", 5)!.GetValue<decimal>());
        Assert.Equal(1.5m, AuditRedactor.Value("Ratio", 1.5)!.GetValue<decimal>());
        Assert.Equal("Monday", AuditRedactor.Value("Day", DayOfWeek.Monday)!.GetValue<string>());
        Assert.Equal("Object", AuditRedactor.Value("Thing", new object())!.GetValue<string>());
        Assert.Equal(DateTime.UnixEpoch.ToString("O"), AuditRedactor.Value("When", DateTime.UnixEpoch)!.GetValue<string>());
        Assert.Equal(1, AuditRedactor.Value("El", JsonDocument.Parse("1").RootElement)!.GetValue<int>());
    }
}
