using DemoAgent.Shared.Security;

namespace DemoAgent.UnitTests.Security;

/// <summary>ADR 0046: spoken emails and phone numbers as speech-to-text writes them are masked too.</summary>
public sealed class PiiMaskSpokenTests
{
    [Theory]
    [InlineData("mail me at jane at acme dot com please", "mail me at j***@acme.com please")]
    [InlineData("It's Jane Dot Doe at Acme Dot Co Dot UK.", "It's J***@acme.co.uk.")]
    [InlineData("priya underscore s at the rate gmail dot com", "p***@gmail.com")]
    [InlineData("send it to jane @ acme.com", "send it to j***@acme.com")]
    [InlineData("jane.doe at acme.com", "j***@acme.com")]
    public void Spoken_emails_are_masked(string text, string expected) => Assert.Equal(expected, PiiMask.Text(text));

    [Theory]
    [InlineData("We meet at noon. Then we decide.")]
    [InlineData("Look at the report at 5 dot 30")]
    [InlineData("Already masked j***@acme.com stays")]
    public void Ordinary_sentences_with_at_are_kept(string text) => Assert.Equal(text, PiiMask.Text(text));

    [Theory]
    [InlineData("call nine eight seven six five four three two one zero", "call ********10")]
    [InlineData("it's plus nine one, nine eight seven six five, four three two one oh", "it's **********10")]
    [InlineData("my number is double five triple three four four one two nine", "my number is ********29")]
    [InlineData("98765 four three two one zero is my cell", "********10 is my cell")]
    [InlineData("Nine-Eight-Seven-Six-Five-Four-Three-Two-One-Zero", "********10")]
    public void Spoken_phone_numbers_are_masked(string text, string expected) => Assert.Equal(expected, PiiMask.Text(text));

    [Theory]
    [InlineData("98765–43210", "********10")]
    [InlineData("987 654 3210", "********10")]
    [InlineData("9-8-7-6-5-4-3-2-1-0", "********10")]
    public void Digit_sequences_with_spaces_and_dashes_are_masked(string text, string expected) =>
        Assert.Equal(expected, PiiMask.Text(text));

    [Theory]
    [InlineData("one two three four, we have twenty five seats")]
    [InlineData("Option one of two, then three or four more steps")]
    [InlineData("We need 25 seats by 2026-12-18 and 3 admins")]
    [InlineData("one two three 4567")]
    public void Short_number_runs_are_kept(string text) => Assert.Equal(text, PiiMask.Text(text));
}
