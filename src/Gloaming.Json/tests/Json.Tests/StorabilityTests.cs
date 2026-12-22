using System.Text;
using System.Text.Json;

namespace Gloaming.Json.Tests;

// PostgreSQL jsonb stores numbers as numeric and strings as text. The Messaging inbox provider
// suite checks these limits against an actual server; this suite checks each edge.
public sealed class StorabilityTests
{
    // Zero renders as "0" whatever its exponent, so these reach the exponent bound. The limits on
    // digits are reached within the expansion bound below.
    [Theory]
    [InlineData("0e131073")]
    [InlineData("0e1073741822")]
    [InlineData("-0.0E+1073741822")]
    public void Zero_WithALargeExponentWithinNumericRange_IsAdmitted(string json)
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
    public void Number_BeyondThePostgresNumericRange_IsRejected(string json)
    {
        AssertOutsideNumeric(json);
    }

    // Each limit is reached with an exponent of at most 32 more digits than are written, and
    // one more digit is outside numeric's range.
    [Fact]
    public void Digits_ReachingTheNumericLimitByExponent_AreAdmittedOnlyUpToIt()
    {
        string integer = "1" + new string('0', 131_040);
        AssertAccepted(integer + "e31");
        AssertAccepted("-" + integer + "e31");
        AssertOutsideNumeric(integer + "e32");

        string fraction = "0." + new string('0', 16_350) + "1";
        AssertAccepted(fraction + "e-32");
        AssertAccepted("-" + fraction + "e-32");
        AssertOutsideNumeric(fraction + "e-33");

        string zero = "0." + new string('0', 16_350);
        AssertAccepted(zero + "e-33");
        AssertOutsideNumeric(zero + "e-34");
    }

    // PostgreSQL stores and renders every jsonb number positionally. A number may render at most
    // 32 characters longer than written, so a store's size budget also bounds what reads render.
    [Theory]
    [InlineData("1e35")]
    [InlineData("-1e35")]
    [InlineData("1.5e36")]
    [InlineData("1e-35")]
    [InlineData("-1e-35")]
    [InlineData("0e-35")]
    [InlineData("12345e-39")]
    [InlineData("1E+35")]
    [InlineData("1E+36")]
    [InlineData("0.0e-36")]
    public void Number_RenderingAtMost32CharactersLonger_IsAdmitted(string json)
    {
        AssertAccepted(json);
    }

    [Theory]
    [InlineData("1e36")]
    [InlineData("-1e36")]
    [InlineData("1.5e38")]
    [InlineData("1e-36")]
    [InlineData("-1e-36")]
    [InlineData("0e-36")]
    [InlineData("0.0e-37")]
    [InlineData("12345e-40")]
    [InlineData("1E+37")]
    [InlineData("1e131000")]
    [InlineData("1e131071")]
    [InlineData("-1e131071")]
    [InlineData("9.99e131071")]
    [InlineData("1.000e131071")]
    [InlineData("0.1e131072")]
    [InlineData("1e-16383")]
    [InlineData("-1e-16383")]
    [InlineData("1.5e-16382")]
    [InlineData("0e-16383")]
    public void Number_RenderingOver32CharactersLonger_IsRejected(string json)
    {
        using var document = JsonDocument.Parse(json);

        Assert.Equal(
            "The value contains a number whose positional form, as PostgreSQL renders it, is more than 32 characters longer than its JSON text.",
            Assert
                .Throws<JsonException>(() => JsonAdmission.Admit(document.RootElement, "value"))
                .Message
        );
    }

    // System.Text.Json writes doubles of magnitude in [1e-4, 1e17) positionally and others with
    // an exponent; the bound admits every double in [1e-35, 1e37), not 1e37, double.MaxValue or
    // double.Epsilon.
    [Theory]
    [InlineData(1e36, true)]
    [InlineData(-9.87654321e36, true)]
    [InlineData(1e-35, true)]
    [InlineData(6.02214076e23, true)]
    [InlineData(3.4028234663852886e38, true)]
    [InlineData(1e37, false)]
    [InlineData(1e-36, false)]
    [InlineData(double.MaxValue, false)]
    [InlineData(double.Epsilon, false)]
    public void SerializedDouble_InOrOutOfTheExpansionBound_IsAdmittedOnlyInside(
        double number,
        bool admitted
    )
    {
        var value = JsonSerializer.SerializeToElement(number);

        if (admitted)
            Assert.Equal(value.GetRawText(), JsonAdmission.Admit(value, "value").GetRawText());
        else
            Assert.Throws<JsonException>(() => JsonAdmission.Admit(value, "value"));
    }

    [Fact]
    public void ExpansionRefusal_ForANamedSubject_NamesItButNotTheValue()
    {
        using var document = JsonDocument.Parse("{\"amount\":1e131000}");

        var rejection = Assert.Throws<JsonException>(() =>
            JsonAdmission.Admit(document.RootElement, "audit detail")
        );
        Assert.Equal(
            "The audit detail contains a number whose positional form, as PostgreSQL renders it, is more than 32 characters longer than its JSON text.",
            rejection.Message
        );
    }

    // System.Text.Json parses these documents without validating the UTF-8 inside strings.
    [Theory]
    [InlineData("string value")]
    [InlineData("property name")]
    [InlineData("top-level string")]
    [InlineData("truncated sequence")]
    [InlineData("overlong encoding")]
    [InlineData("encoded surrogate")]
    public void InvalidUtf8_InAString_IsRejectedAsInvalidJson(string defect)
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
    public void Digits_WrittenInFullUpToTheNumericLimit_AreAdmittedOnlyUpToIt()
    {
        AssertAccepted("1" + new string('0', 131_071));
        AssertOutsideNumeric("1" + new string('0', 131_072));
        AssertAccepted("0." + new string('0', 16_383));
        AssertOutsideNumeric("0." + new string('0', 16_384));
    }

    [Fact]
    public void NumericRangeRefusal_ForANamedSubject_NamesItAndTheLimits()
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
    public void EscapedCharacter_PostgresTextCannotStore_IsRejected(string json)
    {
        AssertRejected(json);
    }

    [Theory]
    [InlineData("\"\\u0001\"")]
    [InlineData("\"\\ud83d\\ude00\"")]
    [InlineData("\"\\uD83D\\uDE00\"")]
    [InlineData("{\"\\udbff\\udfff\":\"\\ud800\\udc00\"}")]
    [InlineData("\"\\uffff\"")]
    public void EscapedCharacter_PostgresTextCanStore_IsAdmitted(string json)
    {
        AssertAccepted(json);
    }

    [Fact]
    public void StringRefusal_ForANamedSubject_NamesItButNotTheValue()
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

    // The numeric range is checked before the expansion bound, so these keep their own message.
    private static void AssertOutsideNumeric(string json)
    {
        using var document = JsonDocument.Parse(Encoding.UTF8.GetBytes(json));
        Assert.StartsWith(
            "The value contains a number outside PostgreSQL's numeric range",
            Assert
                .Throws<JsonException>(() => JsonAdmission.Admit(document.RootElement, "value"))
                .Message,
            StringComparison.Ordinal
        );
    }
}
