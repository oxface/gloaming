using System.Text;
using System.Text.Json;

namespace Gloaming.Json.Tests;

public sealed class BudgetTests
{
    private const int Budget = 1_048_576;

    // Raw JSON and the PostgreSQL jsonb text it renders. The Messaging inbox provider suite
    // checks these renderings against an actual server; this suite checks admission arithmetic.
    public static TheoryData<string, string> Renderings =>
        new()
        {
            { "1.50", "1.50" },
            { "1.5e-3", "0.0015" },
            { "100e-2", "1.00" },
            { "-0.0", "0.0" },
            { "-12.5E+2", "-1250" },
            { "0e5", "0" },
            { "0e-5", "0.00000" },
            { "-0", "0" },
            { "12345678901234567890", "12345678901234567890" },
            { "1E2", "100" },
            { "0.001", "0.001" },
            { "123.4e-1", "12.34" },
            { "\"\\u00e9\\n\\/\\u0001\\\"\\\\\"", "\"é\\n/\\u0001\\\"\\\\\"" },
            { "\"\\ud83d\\ude00\"", "\"😀\"" },
            { "\"é\"", "\"é\"" },
            {
                "{\"b\" : 1,\"a\":[ true , false,null ] }",
                "{\"a\": [true, false, null], \"b\": 1}"
            },
            { "{ }", "{}" },
            { "[ ]", "[]" },
        };

    [Theory]
    [MemberData(nameof(Renderings))]
    public void CanonicalRenderingAtTheBudgetIsAcceptedAndOneMoreByteIsRejected(
        string raw,
        string rendered
    )
    {
        int pad = Budget - Encoding.UTF8.GetByteCount(rendered) - "[, \"\"]".Length;

        AssertAccepted(Padded(raw, pad));
        AssertRejected(Padded(raw, pad + 1));
    }

    [Fact]
    public void RawStringValueAtTheBudgetIsAcceptedAndOneMoreByteIsRejected()
    {
        int pad = Budget - "[\"\"]".Length;

        AssertAccepted($"[\"{new string('x', pad)}\"]");
        AssertRejected($"[\"{new string('x', pad + 1)}\"]");
    }

    [Fact]
    public void ExponentExpansionCountsTowardTheBudgetWithoutChangingTheRetainedText()
    {
        // Eight 131,001-digit renderings plus separators fit; a ninth does not.
        string eight = Repeated("1e131000", 8);
        AssertAccepted(eight);
        AssertRejected(Repeated("1e131000", 9));

        using var document = JsonDocument.Parse(eight);
        Assert.Equal(eight, JsonAdmission.Admit(document.RootElement, "value").GetRawText());
    }

    // These renderings exceed the budget, and the numeric range rejects each number first.
    [Theory]
    [InlineData("1e1048576")]
    [InlineData("-1e1048575")]
    [InlineData("1e-1048575")]
    [InlineData("0e-1048575")]
    [InlineData("1e99999999999999999999999999999999")]
    [InlineData("1e-99999999999999999999999999999999")]
    [InlineData("[0.5e-524287, 0.5e-524287]")]
    public void SingleCompactNumbersWhoseRenderingExceedsTheBudgetAreRejected(string json)
    {
        AssertRejected(json);
    }

    // A single number within the numeric range renders below the budget; zero renders as "0"
    // for every positive exponent that numeric input accepts.
    [Theory]
    [InlineData("1e131071")]
    [InlineData("-1e-16383")]
    [InlineData("0e1073741822")]
    public void CompactNumbersRenderingWithinTheBudgetAreAccepted(string json)
    {
        AssertAccepted(json);
    }

    [Fact]
    public void RawFormattingThatJsonbDiscardsDoesNotCountTowardTheBudget()
    {
        string spaced = "[1," + new string(' ', Budget) + "2]";

        AssertAccepted(spaced);
    }

    [Fact]
    public void RejectionNamesTheCallersSubjectAndTheBudget()
    {
        using var document = JsonDocument.Parse($"[\"{new string('x', Budget)}\"]");

        var rejection = Assert.ThrowsAny<JsonException>(() =>
            JsonAdmission.Admit(document.RootElement, "audit detail")
        );
        Assert.Equal(
            "The audit detail exceeds 1048576 bytes of canonical JSON.",
            rejection.Message
        );
    }

    private static string Padded(string raw, int pad) => $"[{raw}, \"{new string('x', pad)}\"]";

    private static string Repeated(string value, int count) =>
        "[" + string.Join(",", Enumerable.Repeat(value, count)) + "]";

    private static void AssertAccepted(string json)
    {
        using var document = JsonDocument.Parse(json);
        _ = JsonAdmission.Admit(document.RootElement, "value");
    }

    private static void AssertRejected(string json)
    {
        using var document = JsonDocument.Parse(json);
        Assert.ThrowsAny<JsonException>(() => JsonAdmission.Admit(document.RootElement, "value"));
    }
}
