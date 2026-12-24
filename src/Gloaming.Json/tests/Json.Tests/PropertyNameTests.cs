using System.Text.Json;

namespace Gloaming.Json.Tests;

// A database can keep only the last of repeated names, compared after decoding escapes.
public sealed class PropertyNameTests
{
    [Theory]
    [InlineData("""{"secretName":1,"secretName":2}""")]
    [InlineData("""{"outer":[{"secretName":1,"secretName":2}]}""")]
    [InlineData("""{"secretName":1,"\u0073ecretName":2}""")]
    [InlineData("""[[{"a":{"secretName":1,"other":0,"secretName":1}}]]""")]
    public void RepeatedName_AtAnyDepth_IsRejectedWithoutBeingQuoted(string json)
    {
        using var document = JsonDocument.Parse(json);

        var rejected = Assert.Throws<JsonException>(() =>
            JsonAdmission.Admit(document.RootElement, "value")
        );
        Assert.DoesNotContain("secret", rejected.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"a":{"b":1},"c":{"b":1},"d":[{"b":1},{"b":2}],"B":1,"b":2}""")]
    [InlineData("""{"a":1,"A":2}""")]
    [InlineData("""[{"a":1},{"a":1}]""")]
    [InlineData("""{"a":{"a":{"a":1}}}""")]
    [InlineData("""{}""")]
    [InlineData("1")]
    [InlineData("null")]
    public void Names_UniqueWithinEachObject_AreAdmitted(string json)
    {
        using var document = JsonDocument.Parse(json);

        Assert.Equal(json, JsonAdmission.Admit(document.RootElement, "value").GetRawText());
    }
}
