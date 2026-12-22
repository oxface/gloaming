using System.Text.Json;

namespace Gloaming.Json.Tests;

// PostgreSQL renders a jsonb value with a space after every ',' and ':'. Compaction removes the
// whitespace between tokens and copies strings, escapes included, unchanged.
public sealed class JsonbRenderingTests
{
    [Theory]
    [InlineData("[0, 1, 2]", "[0,1,2]")]
    [InlineData("{\"a\": [1, {\"b\": null}], \"c\": true}", "{\"a\":[1,{\"b\":null}],\"c\":true}")]
    [InlineData(" \t\r\n{ \"a\" :\n1 }\r\n", "{\"a\":1}")]
    [InlineData("7", "7")]
    [InlineData("\"\"", "\"\"")]
    public void Whitespace_BetweenTokens_IsRemoved(string rendered, string compact)
    {
        Assert.Equal(compact, JsonbRendering.Compact(rendered));
    }

    // Whitespace between two escaped quotes: a compactor that ignored escapes would resynchronize
    // on the next quote and strip the space inside the string.
    [Theory]
    [InlineData("""{"s": "a, b: \"c d\" e"}""", """{"s":"a, b: \"c d\" e"}""")]
    [InlineData("""["a \\", "b"]""", """["a \\","b"]""")]
    [InlineData("""["\\\" x", 1]""", """["\\\" x",1]""")]
    [InlineData("""{"k e y": "\u00e9 \n \/"}""", """{"k e y":"\u00e9 \n \/"}""")]
    public void Strings_WithSpacesAndEscapes_AreCopiedUnchanged(string rendered, string compact)
    {
        string result = JsonbRendering.Compact(rendered);

        Assert.Equal(compact, result);
        using var before = JsonDocument.Parse(rendered);
        using var after = JsonDocument.Parse(result);
        Assert.True(JsonElement.DeepEquals(before.RootElement, after.RootElement));
    }

    // Numbers keep the positional form PostgreSQL renders them in.
    [Fact]
    public void Numbers_InPositionalForm_AreCopiedUnchanged()
    {
        Assert.Equal(
            "[100000000000000000000000000000000000,-0.00001,1.50]",
            JsonbRendering.Compact("[100000000000000000000000000000000000, -0.00001, 1.50]")
        );
    }

    [Fact]
    public void NullText_AsTheRenderedValue_IsRejected()
    {
        Assert.Throws<ArgumentNullException>(() => JsonbRendering.Compact(null!));
    }
}
