using System.Text.Json;
using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Endpoints;

namespace DemoAgent.UnitTests.Api;

public sealed class PersonaVoicesTests
{
    private static JsonElement El(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Theory]
    [InlineData("""{"provider":"piper"}""", true)]
    [InlineData("""{"voices":null}""", true)]
    [InlineData("""{"voices":{"hi":"hi_IN-pratham-medium","en":"en-IN-NeerjaNeural"}}""", true)]
    [InlineData("""{"voices":["hi"]}""", false)]
    [InlineData("""{"voices":{"hi":"../../etc/passwd"}}""", false)]
    [InlineData("""{"voices":{"hi":"a..b"}}""", false)]
    [InlineData("""{"voices":{"hi":1}}""", false)]
    [InlineData("""{"voices":{"HI":"x"}}""", false)]
    [InlineData("""{"voices":{"ta":"x"}}""", false)]
    public void Voices_must_map_persona_languages_to_safe_ids(string voice, bool valid)
    {
        Assert.Equal(valid, PersonaVoices.AreValid(El(voice), ["en", "hi"]));
    }

    [Fact]
    public void Voices_without_languages_only_check_the_format()
    {
        Assert.True(PersonaVoices.AreValid(El("""{"voices":{"ta":"x"}}"""), null));
        Assert.True(PersonaVoices.AreValid(El("[]"), null));
        Assert.False(PersonaVoices.IsSafeVoiceId(null));
    }

    [Fact]
    public void Persona_validator_rejects_unsafe_per_language_voices()
    {
        var validator = new PersonaRequestValidator();
        PersonaRequest Request(string voice) => new("Ava", "Ava from Acme", null, El(voice), ["en", "hi"], "en", null,
            El("[]"), null, null, null, null);

        Assert.True(validator.Validate(Request("""{"voices":{"hi":"hi_IN-pratham-medium"}}""")).IsValid);
        var result = validator.Validate(Request("""{"voices":{"hi":"../x"}}"""));
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.ErrorMessage.Contains("voice.voices", StringComparison.Ordinal));
    }
}
