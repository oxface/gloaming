namespace Gloaming.Json.Tests;

// PostgreSQL text cannot hold NUL, and Npgsql writes text as strict UTF-8, which has no encoding
// for an unpaired surrogate. The length bound keeps every admitted value within 768 UTF-8 bytes.
// The Messaging and Auditing provider suites check the admitted limits against a server.
public sealed class TextAdmissionTests
{
    [Fact]
    public void TheBoundIs256CodeUnits()
    {
        Assert.Equal(256, TextAdmission.MaximumLength);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(255)]
    [InlineData(256)]
    public void TextWithinTheBoundIsAdmitted(int length)
    {
        TextAdmission.Admit(new string('k', length), "key");
    }

    [Fact]
    public void NullAndBlankTextAreLeftToTheCaller()
    {
        TextAdmission.Admit(null, "key");
        TextAdmission.Admit("", "key");
        TextAdmission.Admit(" \t", "key");
    }

    [Theory]
    [InlineData(257)]
    [InlineData(1024 * 1024)]
    public void TextLongerThan256CodeUnitsIsRejected(int length)
    {
        var rejection = Assert.Throws<ArgumentException>(() =>
            TextAdmission.Admit(new string('k', length), "key")
        );

        Assert.Equal("key", rejection.ParamName);
        Assert.Equal(
            "Text cannot exceed 256 UTF-16 code units. (Parameter 'key')",
            rejection.Message
        );
    }

    [Fact]
    public void ASurrogatePairCountsAsTwoCodeUnits()
    {
        string pairs = string.Concat(Enumerable.Repeat("\ud83d\ude00", 128));

        TextAdmission.Admit(pairs, "key");
        Assert.Throws<ArgumentException>(() => TextAdmission.Admit("a" + pairs, "key"));
    }

    [Theory]
    [InlineData("\0")]
    [InlineData("a\0b")]
    [InlineData("ab\0")]
    public void TextContainingNulIsRejected(string value)
    {
        var rejection = Assert.Throws<ArgumentException>(() => TextAdmission.Admit(value, "key"));

        Assert.Equal("key", rejection.ParamName);
        Assert.StartsWith(
            "Text cannot contain NUL characters, which PostgreSQL text cannot store.",
            rejection.Message
        );
    }

    // Cases are named so the theory data itself stays well-formed.
    private static readonly Dictionary<string, string> UnpairedSurrogates = new()
    {
        ["lone high"] = "ab\ud800cd",
        ["trailing high"] = "abc\udbff",
        ["lone low"] = "ab\udc00cd",
        ["leading low"] = "\udfffabc",
        ["reversed pair"] = "ab\udc00\ud800cd",
        ["low before low"] = "a\udc00\udc00b",
        ["high before high"] = "a\ud83d\ud83d\ude00b",
    };

    public static TheoryData<string> UnpairedSurrogateCases() => [.. UnpairedSurrogates.Keys];

    [Theory]
    [MemberData(nameof(UnpairedSurrogateCases))]
    public void TextWithAnUnpairedSurrogateIsRejected(string surrogate)
    {
        var rejection = Assert.Throws<ArgumentException>(() =>
            TextAdmission.Admit(UnpairedSurrogates[surrogate], "key")
        );

        Assert.Equal("key", rejection.ParamName);
        Assert.StartsWith(
            "Text cannot contain an unpaired surrogate, which has no UTF-8 encoding for PostgreSQL text.",
            rejection.Message
        );
    }

    [Fact]
    public void SurrogatePairsAreAdmitted()
    {
        // U+1F600 and U+10FFFF, including a pair at each end of the value.
        TextAdmission.Admit("\ud83d\ude00a\udbff\udfffb\ud83d\ude00", "key");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void ABlankParameterNameIsRejected(string? paramName)
    {
        Assert.ThrowsAny<ArgumentException>(() => TextAdmission.Admit("key", paramName!));
    }
}
