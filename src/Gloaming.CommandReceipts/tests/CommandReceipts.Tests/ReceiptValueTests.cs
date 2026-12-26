namespace Gloaming.CommandReceipts.Tests;

// What a receipt's key and result accept, before any store sees them.
public sealed class ReceiptValueTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void FormatVersion_ZeroOrNegative_IsRejected(int version) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new CommandReceiptContent(version, "r"));

    [Fact]
    public void KeyOrResult_WithAnEmptyNulOrOverlongKeyPartOrNullPayload_IsRejectedOnConstruction()
    {
        Assert.Equal("scopeKey", KeyRejection("", "publish"));
        Assert.Equal("operation", KeyRejection("scope", ""));
        Assert.Equal("scopeKey", KeyRejection(new string('a', 257), "publish"));
        Assert.Equal("operation", KeyRejection("scope", new string('a', 129)));
        Assert.Equal("scopeKey", KeyRejection("scope\0", "publish"));
        Assert.Equal(
            "operationId",
            Assert
                .Throws<ArgumentOutOfRangeException>(() =>
                    new CommandReceiptKey("scope", "publish", Guid.Empty)
                )
                .ParamName
        );
        Assert.Equal(
            "payload",
            Assert
                .Throws<ArgumentNullException>(() => new CommandReceiptContent(1, null!))
                .ParamName
        );
    }

    // SQL Server ignores trailing spaces when it compares nvarchar, Npgsql refuses an unpaired
    // surrogate and Microsoft.Data.Sqlite replaces it, so no key may carry either.
    public static TheoryData<string> UnstorableKeyText =>
        ["trailing-space", "unpaired-high", "unpaired-low", "reversed-pair"];

    [Theory]
    [MemberData(nameof(UnstorableKeyText))]
    public void KeyText_WithATrailingSpaceOrUnpairedSurrogate_IsRejected(string name)
    {
        string text = name switch
        {
            "trailing-space" => "tenant ",
            "unpaired-high" => "tenant\uD800",
            "unpaired-low" => "\uDC00tenant",
            _ => "tenant\uDC00\uD800",
        };

        Assert.Equal("scopeKey", KeyRejection(text, "publish"));
        Assert.Equal("operation", KeyRejection("tenant", text));
        Assert.Equal(
            " leading\uD83D\uDE00",
            new CommandReceiptKey(" leading\uD83D\uDE00", "publish ok", Guid.NewGuid()).ScopeKey
        );
    }

    // PostgreSQL text can't hold NUL, Npgsql refuses an unpaired surrogate, and SqlClient and
    // Microsoft.Data.Sqlite replace it with U+FFFD, so no store would keep such a result exactly.
    public static TheoryData<string> UnstorableResult =>
        ["nul", "unpaired-high", "unpaired-low", "reversed-pair"];

    [Theory]
    [MemberData(nameof(UnstorableResult))]
    public void Result_OutsideTheTextRule_IsRejectedOnConstruction(string name)
    {
        string text = name switch
        {
            "nul" => "in\0put",
            "unpaired-high" => "input\uD800",
            "unpaired-low" => "\uDC00input",
            _ => "input\uDC00\uD800",
        };

        Assert.Throws<ArgumentException>("payload", () => new CommandReceiptContent(1, text));
    }

    [Fact]
    public void Result_AsText_NamesItsFormatVersionAndNotItsPayload()
    {
        string text = new CommandReceiptContent(4711, "cargo").ToString();

        Assert.Contains("4711", text);
        Assert.DoesNotContain("cargo", text);
    }

    // The exact type and the parameter the key names, so a refusal of the other field or for
    // another reason cannot pass.
    private static string? KeyRejection(string scopeKey, string operation) =>
        Assert
            .Throws<ArgumentException>(() =>
                new CommandReceiptKey(scopeKey, operation, Guid.NewGuid())
            )
            .ParamName;
}
