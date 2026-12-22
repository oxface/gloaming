using System.Text;
using System.Text.Json;

namespace Gloaming.Json.Tests;

// The size budget counts the UTF-8 bytes of the JSON text as given: whitespace, escapes and
// exponents count as written, which is the text SQL Server and SQLite store and the text every
// database parses.
public sealed class BudgetTests
{
    private const int Budget = 1_048_576;

    [Fact]
    public void DefaultMaximumBytes_AsPublished_IsOneMebibyte()
    {
        Assert.Equal(Budget, JsonAdmission.DefaultMaximumBytes);
    }

    // Each sample is padded to exactly the budget; one more byte is refused.
    [Theory]
    [InlineData("1")]
    [InlineData("1e35")]
    [InlineData("\"\\u00e9\\n\\/\\u0001\"")]
    [InlineData("\"é\"")]
    [InlineData("{ \"b\" : 1,\"a\":[ true , false,null ] }")]
    public void Text_AtTheByteBudgetOrOneByteOver_IsAdmittedOnlyAtTheBudget(string raw)
    {
        int pad = Budget - Encoding.UTF8.GetByteCount(raw) - "[,\"\"]".Length;

        AssertWithin(Padded(raw, pad), Budget);
        AssertRefused(Padded(raw, pad + 1), Budget);
    }

    [Fact]
    public void Whitespace_BetweenTokens_CountsTowardTheBudget()
    {
        string spaced = "[1," + new string(' ', Budget) + "2]";

        AssertRefused(spaced, Budget);
    }

    // The default encoder writes '<' as \u003C: six bytes of text for one character.
    [Fact]
    public void EscapedCharacters_InAString_CountAsWritten()
    {
        string escaped = JsonSerializer.Serialize(new string('<', 300_000));

        Assert.Equal(1_800_002, Encoding.UTF8.GetByteCount(escaped));
        AssertRefused(escaped, Budget);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(64)]
    [InlineData(4 * Budget)]
    public void Text_AtACallerSuppliedBudgetOrOneByteOver_IsAdmittedOnlyAtTheBudget(int budget)
    {
        AssertWithin(Text(budget), budget);
        AssertRefused(Text(budget + 1), budget);

        static string Text(int length) => $"\"{new string('x', length - 2)}\"";
    }

    [Fact]
    public void OversizedValue_WithoutASizeCheck_IsAdmitted()
    {
        using var document = JsonDocument.Parse($"\"{new string('x', 2 * Budget)}\"");

        Assert.Equal(
            2 * Budget + 2,
            JsonAdmission.Admit(document.RootElement, "value").GetRawText().Length
        );
    }

    [Fact]
    public void Rejection_OverTheBudget_NamesTheSubjectAndTheBudget()
    {
        using var document = JsonDocument.Parse("[\"secret\"]");

        var rejection = Assert.Throws<JsonException>(() =>
            JsonAdmission.AdmitSize(document.RootElement, "audit detail", 9)
        );
        Assert.Equal("The audit detail exceeds 9 bytes of JSON text.", rejection.Message);
    }

    [Fact]
    public void Size_OfAnOversizedValue_IsCheckedWithoutACopy()
    {
        byte[] json = Encoding.UTF8.GetBytes("\"" + new string('x', 2 * Budget) + "\"");
        using var document = JsonDocument.Parse(json);
        Assert.Throws<JsonException>(() =>
            JsonAdmission.AdmitSize(document.RootElement, "value", Budget)
        );

        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<JsonException>(() =>
            JsonAdmission.AdmitSize(document.RootElement, "value", Budget)
        );
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.InRange(allocated, 0, json.Length / 16);
    }

    [Fact]
    public void SizeCheckArguments_UndefinedBlankOrNotPositive_AreArgumentErrors()
    {
        using var document = JsonDocument.Parse("{}");

        Assert.Equal(
            "value",
            Assert
                .Throws<ArgumentException>(() => JsonAdmission.AdmitSize(default, "value", 1))
                .ParamName
        );
        Assert.Throws<ArgumentNullException>(() =>
            JsonAdmission.AdmitSize(document.RootElement, null!, 1)
        );
        Assert.Throws<ArgumentException>(() =>
            JsonAdmission.AdmitSize(document.RootElement, " ", 1)
        );
        Assert.Equal(
            "maximumBytes",
            Assert
                .Throws<ArgumentOutOfRangeException>(() =>
                    JsonAdmission.AdmitSize(document.RootElement, "value", 0)
                )
                .ParamName
        );
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            JsonAdmission.AdmitSize(document.RootElement, "value", -1)
        );
    }

    private static string Padded(string raw, int pad) => $"[{raw},\"{new string('x', pad)}\"]";

    private static void AssertWithin(string json, int budget)
    {
        using var document = JsonDocument.Parse(json);
        JsonAdmission.AdmitSize(document.RootElement, "value", budget);
        Assert.Equal(json, JsonAdmission.Admit(document.RootElement, "value").GetRawText());
    }

    private static void AssertRefused(string json, int budget)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Throws<JsonException>(() =>
            JsonAdmission.AdmitSize(document.RootElement, "value", budget)
        );
    }
}
