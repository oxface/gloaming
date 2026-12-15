using System.Text;
using System.Text.Json;

namespace Gloaming.Json.Tests;

// PostgreSQL jsonb stores numbers as numeric and strings as text. The Messaging inbox provider
// suite checks these limits against an actual server; this suite checks each edge.
public sealed class StorabilityTests
{
    private const int Budget = 1_048_576;

    [Theory]
    [InlineData("1e131071")]
    [InlineData("-1e131071")]
    [InlineData("9.99e131071")]
    [InlineData("1.000e131071")]
    [InlineData("0.1e131072")]
    [InlineData("1e-16383")]
    [InlineData("-1e-16383")]
    [InlineData("1.5e-16382")]
    [InlineData("0e-16383")]
    [InlineData("0e131073")]
    [InlineData("0e1073741822")]
    [InlineData("-0.0E+1073741822")]
    public void NumbersAtPostgresNumericLimitsAreAdmitted(string json)
    {
        AssertAccepted(json);
    }

    [Theory]
    [InlineData("1e131072")]
    [InlineData("-1e131072")]
    [InlineData("10e131071")]
    [InlineData("1.0e131072")]
    [InlineData("0.1e131073")]
    [InlineData("1e-16384")]
    [InlineData("-1e-16384")]
    [InlineData("1.5e-16383")]
    [InlineData("0e-16384")]
    [InlineData("0.0e-16383")]
    [InlineData("0e1073741823")]
    [InlineData("0e1073741824")]
    [InlineData("-0.0E+1073741823")]
    [InlineData("0e99999999999999999999999999999999")]
    public void NumbersBeyondPostgresNumericLimitsAreRejected(string json)
    {
        AssertRejected(json);
    }

    // System.Text.Json parses these documents without validating the UTF-8 inside strings.
    [Theory]
    [InlineData("string value")]
    [InlineData("property name")]
    [InlineData("top-level string")]
    [InlineData("truncated sequence")]
    [InlineData("overlong encoding")]
    [InlineData("encoded surrogate")]
    public void InvalidUtf8IsRejectedAsJson(string defect)
    {
        byte[] json = defect switch
        {
            "string value" => Splice("""{"a":[1,"x#"]}""", 0xFF),
            "property name" => Splice("""{"a":{"#":1}}""", 0xFF),
            "top-level string" => Splice("\"#\"", 0xFF),
            "truncated sequence" => Splice("""{"a":"#"}""", 0xC3),
            "overlong encoding" => Splice("""{"a":"#"}""", 0xC0, 0x80),
            "encoded surrogate" => Splice("""{"a":"#"}""", 0xED, 0xA0, 0x80),
            _ => throw new ArgumentOutOfRangeException(nameof(defect)),
        };
        using var document = JsonDocument.Parse(json);

        Assert.Equal(
            "The value contains invalid UTF-8.",
            Assert
                .Throws<JsonException>(() => JsonAdmission.Admit(document.RootElement, "value"))
                .Message
        );
    }

    private static byte[] Splice(string json, params byte[] invalid)
    {
        int at = json.IndexOf('#', StringComparison.Ordinal);
        return
        [
            .. Encoding.UTF8.GetBytes(json[..at]),
            .. invalid,
            .. Encoding.UTF8.GetBytes(json[(at + 1)..]),
        ];
    }

    [Fact]
    public void LiteralDigitsAtTheNumericLimitsAreAdmittedAndOneMoreIsRejected()
    {
        AssertAccepted("1" + new string('0', 131_071));
        AssertRejected("1" + new string('0', 131_072));
        AssertAccepted("0." + new string('0', 16_383));
        AssertRejected("0." + new string('0', 16_384));
    }

    [Fact]
    public void NumbersAtTheNumericLimitsCountTheirFullRenderingAtTheBudget()
    {
        // 1e131071 renders as 131,072 digits and -1e-16383 as "-0." plus 16,383 digits.
        const string numbers = "1e131071, -1e-16383";
        int rendered = 131_072 + 3 + 16_383 + ", ".Length;
        int pad = Budget - rendered - "[, \"\"]".Length;

        AssertAccepted($"[{numbers}, \"{new string('x', pad)}\"]");
        AssertRejected($"[{numbers}, \"{new string('x', pad + 1)}\"]");
    }

    [Fact]
    public void NumericRejectionNamesTheCallersSubjectAndTheLimits()
    {
        using var document = JsonDocument.Parse("{\"amount\":1e131072}");

        var rejection = Assert.ThrowsAny<JsonException>(() =>
            JsonAdmission.Admit(document.RootElement, "audit detail")
        );
        Assert.Equal(
            "The audit detail contains a number outside PostgreSQL's numeric range: more than 131072 integer digits or 16383 fraction digits, or an exponent beyond 1073741822.",
            rejection.Message
        );
    }

    [Theory]
    [InlineData("\"\\u0000\"")]
    [InlineData("{\"\\u0000\":1}")]
    [InlineData("{\"note\":\"before\\u0000after\"}")]
    [InlineData("\"\\ud800\"")]
    [InlineData("\"\\udc00\"")]
    [InlineData("\"\\ude00\\ud83d\"")]
    [InlineData("\"\\ud800\\u0041\"")]
    [InlineData("\"\\ud800x\"")]
    [InlineData("\"\\ud800\\ud800\"")]
    [InlineData("{\"\\udbff\":1}")]
    public void EscapedCharactersThatPostgresTextCannotStoreAreRejected(string json)
    {
        AssertRejected(json);
    }

    [Theory]
    [InlineData("\"\\u0001\"")]
    [InlineData("\"\\ud83d\\ude00\"")]
    [InlineData("\"\\uD83D\\uDE00\"")]
    [InlineData("{\"\\udbff\\udfff\":\"\\ud800\\udc00\"}")]
    [InlineData("\"\\uffff\"")]
    public void EscapedCharactersThatPostgresTextStoresAreAdmitted(string json)
    {
        AssertAccepted(json);
    }

    [Fact]
    public void StringRejectionNamesTheCallersSubjectWithoutTheValue()
    {
        using var document = JsonDocument.Parse("{\"secret\":\"a\\u0000b\"}");

        var rejection = Assert.ThrowsAny<JsonException>(() =>
            JsonAdmission.Admit(document.RootElement, "audit detail")
        );
        Assert.Equal(
            "The audit detail contains an escaped NUL or unpaired surrogate, which PostgreSQL text cannot store.",
            rejection.Message
        );
    }

    private static void AssertAccepted(string json)
    {
        using var document = JsonDocument.Parse(Encoding.UTF8.GetBytes(json));
        Assert.Equal(json, JsonAdmission.Admit(document.RootElement, "value").GetRawText());
    }

    private static void AssertRejected(string json)
    {
        using var document = JsonDocument.Parse(Encoding.UTF8.GetBytes(json));
        Assert.ThrowsAny<JsonException>(() => JsonAdmission.Admit(document.RootElement, "value"));
    }
}
