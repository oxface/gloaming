using System.Text.Json;

namespace Gloaming.Json.Tests;

// PostgreSQL jsonb keeps only the last of repeated object keys, compared after decoding escapes.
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
        Assert.Equal(
            "The value repeats a property name within one object, and PostgreSQL JSONB keeps only the last one.",
            rejected.Message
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
    public void Name_RepeatedAcrossObjectsOrDifferingInCase_IsAdmitted(string json)
    {
        using var document = JsonDocument.Parse(json);

        Assert.Equal(json, JsonAdmission.Admit(document.RootElement, "value").GetRawText());
    }

    [Fact]
    public void RepeatedName_InAValueBreakingAnotherLimit_IsReportedAsThatLimit()
    {
        string deep = new string('[', 65) + """{"a":1,"a":2}""" + new string(']', 65);
        using var tooDeep = JsonDocument.Parse(deep, new JsonDocumentOptions { MaxDepth = 128 });
        using var unstorable = JsonDocument.Parse("""{"a":1,"a":2,"b":1e131072}""");
        using var unpaired = JsonDocument.Parse("""{"\ud800":1,"\ud800":2}""");

        Assert.DoesNotContain(
            "repeats",
            Assert
                .ThrowsAny<JsonException>(() => JsonAdmission.Admit(tooDeep.RootElement, "value"))
                .Message,
            StringComparison.Ordinal
        );
        Assert.StartsWith(
            "The value contains a number outside PostgreSQL's numeric range",
            Assert
                .Throws<JsonException>(() => JsonAdmission.Admit(unstorable.RootElement, "value"))
                .Message,
            StringComparison.Ordinal
        );
        // An unpaired surrogate is unstorable before names are decoded and compared.
        Assert.Equal(
            "The value contains an escaped NUL or unpaired surrogate, which PostgreSQL text cannot store.",
            Assert
                .Throws<JsonException>(() => JsonAdmission.Admit(unpaired.RootElement, "value"))
                .Message
        );
    }
}
