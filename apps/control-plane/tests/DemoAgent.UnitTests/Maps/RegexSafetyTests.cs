using System.Text.Json;
using System.Text.Json.Nodes;
using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Maps;

namespace DemoAgent.UnitTests.Maps;

/// <summary>B-007 / ADR 0040: forbidden-rule patterns are refused at import and on the rule endpoints.</summary>
public sealed class RegexSafetyTests
{
    [Theory]
    [InlineData("(?i)delete account")]
    [InlineData("^(Delete|Remove) (user|account)$")]
    [InlineData(@"\bpay\s+now\b")]
    [InlineData("a{2,}b+c*")]
    [InlineData("(ab){1}")]
    [InlineData("(ab)?x")]
    [InlineData(@"[(+*]+")]
    [InlineData(@"[]a]+")]
    [InlineData(@"\(a+\)+")]
    [InlineData("(?:x+)")]
    public void Accepts_ordinary_patterns(string pattern) => Assert.Null(RegexSafety.Problem(pattern));

    [Theory]
    [InlineData("(a+)+$")]
    [InlineData("(a*)*")]
    [InlineData("^(a|aa)+$")]
    [InlineData(@"(\w+\s?){2,}")]
    [InlineData("((ab)+)+")]
    [InlineData("(x(a+)y)*")]
    [InlineData("(a+){2,5}")]
    [InlineData("(?:a|b)+?")]
    [InlineData("(a+)++")]
    public void Refuses_nested_or_alternated_repetition(string pattern) =>
        Assert.Contains("exponential", RegexSafety.Problem(pattern), StringComparison.Ordinal);

    [Theory]
    [InlineData(@"(a)\1")]
    [InlineData(@"(?<x>a)\k<x>")]
    public void Refuses_backreferences(string pattern) =>
        Assert.Contains("backreferences", RegexSafety.Problem(pattern), StringComparison.Ordinal);

    [Fact]
    public void Refuses_long_and_invalid_patterns()
    {
        Assert.Contains("longer than", RegexSafety.Problem(new string('a', RegexSafety.MaxLength + 1)), StringComparison.Ordinal);
        Assert.Null(RegexSafety.Problem(new string('a', RegexSafety.MaxLength)));
        Assert.Contains("not a valid", RegexSafety.Problem("(unclosed"), StringComparison.Ordinal);
        Assert.Contains("not a valid", RegexSafety.Problem("(?P<n>x)"), StringComparison.Ordinal);
    }

    [Fact]
    public void Trailing_backslash_and_lone_parentheses_do_not_break_the_scan()
    {
        // .NET refuses these first; the scanner must still never throw on what reaches it.
        Assert.NotNull(RegexSafety.Problem(@"abc\"));
        Assert.NotNull(RegexSafety.Problem("a)"));
    }

    [Theory]
    [InlineData("element", """{"role":"button","name_regex":"(?i)delete"}""", null)]
    [InlineData("element", """{"testid":"del"}""", null)]
    [InlineData("url", """{"glob":"/admin/**"}""", null)]
    [InlineData("request", """{"method":"DELETE","url_glob":"**/api/**"}""", null)]
    [InlineData("element", """{"role":"button","name":"Delete"}""", "A element rule pattern has")]
    [InlineData("element", """{}""", "A element rule pattern has")]
    [InlineData("url", """{"url_glob":"/x"}""", "A url rule pattern has glob.")]
    [InlineData("request", """{"method":"GET"}""", "A request rule pattern has method, url_glob.")]
    [InlineData("request", """{"method":"BREW","url_glob":"**"}""", "method must be one of")]
    [InlineData("element", """{"role":7}""", "role must be a non-empty string")]
    [InlineData("element", """{"role":""}""", "role must be a non-empty string")]
    [InlineData("element", """{"name_regex":"(a+)+$"}""", "exponential")]
    [InlineData("vibe", """{"glob":"x"}""", "kind must be")]
    [InlineData("url", """[1]""", "pattern must be an object.")]
    public void Pattern_shape_is_checked_per_kind(string kind, string pattern, string? expected)
    {
        using var doc = JsonDocument.Parse(pattern);
        var problem = MapImportRules.PatternProblem(kind, doc.RootElement);
        if (expected is null)
        {
            Assert.Null(problem);
        }
        else
        {
            Assert.Contains(expected, problem, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Import_refuses_a_catastrophic_name_regex_with_a_problem_detail()
    {
        var doc = new JsonObject
        {
            ["format_version"] = 1,
            ["pages"] = new JsonArray(new JsonObject { ["page_key"] = "home", ["url_pattern"] = "/", ["title"] = "Home" }),
            ["forbidden_rules"] = new JsonArray(new JsonObject
            {
                ["kind"] = "element", ["pattern"] = new JsonObject { ["name_regex"] = "^(a|aa)+$" }, ["reason"] = "r",
            }),
        };
        var ex = Assert.Throws<ApiException>(() => MapImporter.Parse(doc.ToJsonString(), "https://demo.acme.test"));
        Assert.Equal("validation_failed", ex.Code);
        Assert.Contains("exponential", Assert.Single(ex.Errors!["forbidden_rules[0].pattern"]), StringComparison.Ordinal);
    }
}
