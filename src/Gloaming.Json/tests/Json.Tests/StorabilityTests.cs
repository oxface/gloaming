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

    // Each limit is reached with an exponent that adds few enough digits for the expansion bound,
    // and one more digit is outside numeric's range.
    [Fact]
    public void Digits_ExtendedByAnExponent_AreAdmittedOnlyUpToTheNumericLimit()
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

    // The read-amplification limit is policy: databases store longer numbers. Each number may be
    // at most 320 characters longer in positional form than written, so a store's size budget
    // also bounds what reads render.
    [Theory]
    [InlineData("1e324")]
    [InlineData("-1e324")]
    [InlineData("1.5e325")]
    [InlineData("1e-324")]
    [InlineData("-1e-324")]
    [InlineData("0e-324")]
    [InlineData("12345e-328")]
    [InlineData("1E+325")]
    [InlineData("0.0e-325")]
    public void Number_AtTheExpansionLimit_IsAdmitted(string json)
    {
        AssertAccepted(json);
    }

    [Theory]
    [InlineData("1e325")]
    [InlineData("-1e325")]
    [InlineData("1.5e327")]
    [InlineData("1e-325")]
    [InlineData("-1e-325")]
    [InlineData("0e-325")]
    [InlineData("0.0e-326")]
    [InlineData("12345e-329")]
    [InlineData("1E+326")]
    [InlineData("1e131000")]
    [InlineData("1e131071")]
    [InlineData("-1e131071")]
    [InlineData("9.99e131071")]
    [InlineData("1.000e131071")]
    [InlineData("0.1e131072")]
    [InlineData("1E-16383")]
    [InlineData("-1e-16383")]
    [InlineData("1.5e-16382")]
    [InlineData("0e-16383")]
    public void Number_OverTheExpansionLimit_IsRejected(string json)
    {
        using var document = JsonDocument.Parse(json);

        Assert.Equal(
            "The value contains a number beyond the read-amplification limit: its positional form is more than 320 characters longer than its JSON text.",
            Assert
                .Throws<JsonException>(() => JsonAdmission.Admit(document.RootElement, "value"))
                .Message
        );
    }

    // Every finite double is admitted as System.Text.Json writes it. The first four expand the most:
    // the largest and smallest magnitudes, of either sign.
    [Theory]
    [InlineData(double.MaxValue)]
    [InlineData(double.MinValue)]
    [InlineData(double.Epsilon)]
    [InlineData(-double.Epsilon)]
    [InlineData(2.2250738585072014e-308)]
    [InlineData(1e308)]
    [InlineData(1e-323)]
    [InlineData(1e37)]
    [InlineData(3.2e-41)]
    [InlineData(6.02214076e23)]
    [InlineData(3.4028234663852886e38)]
    public void SerializedDouble_OfAnyFiniteMagnitude_IsAdmitted(double number)
    {
        var value = JsonSerializer.SerializeToElement(number);

        Assert.Equal(value.GetRawText(), JsonAdmission.Admit(value, "value").GetRawText());
    }

    [Fact]
    public void ExpansionRejection_ForANamedSubject_NamesItButNotTheValue()
    {
        using var document = JsonDocument.Parse("{\"amount\":1e131000}");

        var rejection = Assert.Throws<JsonException>(() =>
            JsonAdmission.Admit(document.RootElement, "audit detail")
        );
        Assert.Equal(
            "The audit detail contains a number beyond the read-amplification limit: its positional form is more than 320 characters longer than its JSON text.",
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
    public void Digits_WrittenInFull_AreAdmittedOnlyUpToTheNumericLimit()
    {
        AssertAccepted("1" + new string('0', 131_071));
        AssertOutsideNumeric("1" + new string('0', 131_072));
        AssertAccepted("0." + new string('0', 16_383));
        AssertOutsideNumeric("0." + new string('0', 16_384));
    }

    [Fact]
    public void NumericRangeRejection_ForANamedSubject_NamesItAndTheLimits()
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
    public void StringRejection_ForANamedSubject_NamesItButNotTheValue()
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
