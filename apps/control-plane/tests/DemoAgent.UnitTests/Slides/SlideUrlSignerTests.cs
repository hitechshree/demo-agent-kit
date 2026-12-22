using System.Text.Json;
using DemoAgent.Core.Api.Decks;

namespace DemoAgent.UnitTests.Slides;

/// <summary>Signed slide URLs and the persona opening-slides option (ADR 0032).</summary>
public sealed class SlideUrlSignerTests
{
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static readonly byte[] Key = "unit-test-slide-signing-key-0123456789"u8.ToArray();

    private static string Token(string url) => url[SlideUrlSigner.PathPrefix.Length..];

    [Fact]
    public void A_signed_url_grants_exactly_its_slide_until_it_expires()
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        var signer = new SlideUrlSigner(Key, clock);
        var (tenant, deck) = (Guid.CreateVersion7(), Guid.CreateVersion7());

        var url = signer.Url(tenant, deck, 4);

        Assert.StartsWith("/v1/slides/", url, StringComparison.Ordinal);
        Assert.Equal(new SlideGrant(tenant, deck, 4), signer.Verify(Token(url)));
        clock.Now += SlideUrlSigner.Lifetime;
        Assert.Null(signer.Verify(Token(url)));
    }

    [Fact]
    public void Tampered_foreign_or_malformed_tokens_are_refused()
    {
        var signer = new SlideUrlSigner(Key, TimeProvider.System);
        var token = Token(signer.Url(Guid.CreateVersion7(), Guid.CreateVersion7(), 0));
        var parts = token.Split('.');

        Assert.Null(signer.Verify(string.Join('.', parts[0], parts[1], "1", parts[3], parts[4])));
        Assert.Null(signer.Verify(string.Join('.', Guid.CreateVersion7().ToString("N"), parts[1], parts[2], parts[3], parts[4])));
        Assert.Null(new SlideUrlSigner("another-key-another-key-another-key!!"u8.ToArray(), TimeProvider.System).Verify(token));
        Assert.Null(signer.Verify(string.Join('.', parts[..4]) + ".!!notbase64"));
        Assert.Null(signer.Verify(""));
        Assert.Null(signer.Verify(new string('a', 201)));
        Assert.Null(signer.Verify("a.b.c.d.e"));
        Assert.Null(signer.Verify(string.Join('.', parts[0], parts[1], "-1", parts[3], parts[4])));
    }

    [Fact]
    public void Keys_must_be_long_enough_and_configured_outside_development()
    {
        Assert.Throws<ArgumentException>(() => new SlideUrlSigner([1, 2, 3], TimeProvider.System));
        Assert.Throws<InvalidOperationException>(() => SlideUrlSigner.Create(null, developmentLike: false, TimeProvider.System));
        Assert.NotNull(SlideUrlSigner.Create(null, developmentLike: true, TimeProvider.System));
        var configured = SlideUrlSigner.Create("configured-slide-key-0123456789abcdef", developmentLike: false, TimeProvider.System);
        var url = configured.Url(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
        Assert.NotNull(SlideUrlSigner.Create("configured-slide-key-0123456789abcdef", false, TimeProvider.System).Verify(Token(url)));
        Assert.Throws<ArgumentOutOfRangeException>(() => configured.Url(Guid.Empty, Guid.Empty, -1));
    }

    [Fact]
    public void Meeting_slides_option_round_trips_and_ignores_bad_stored_values()
    {
        var option = new MeetingSlidesOption(Guid.CreateVersion7(), 2, 4);
        using var document = option.ToDocument();
        Assert.Equal(option.DeckId, document.RootElement.GetProperty("deck_id").GetGuid());
        Assert.Equal(option, MeetingSlidesOption.From(document));

        Assert.Null(MeetingSlidesOption.From(null));
        foreach (var json in new[] { "[]", "{\"deck_id\":\"x\"}", "{\"deck_id\":\"00000000-0000-0000-0000-000000000000\",\"from_slide\":1,\"to_slide\":1}",
                     $"{{\"deck_id\":\"{option.DeckId}\",\"from_slide\":3,\"to_slide\":2}}", $"{{\"deck_id\":\"{option.DeckId}\",\"from_slide\":0,\"to_slide\":2}}" })
        {
            using var bad = JsonDocument.Parse(json);
            Assert.Null(MeetingSlidesOption.From(bad));
        }
    }
}
