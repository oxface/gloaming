using Gloaming.Messaging.StorageAuthoring;

namespace Gloaming.Messaging.Tests;

// Dead-letter page admission is database-neutral: each storage package reads the rows with its own
// SQL, and this rule validates the query and binds each continuation to the exact query.
public sealed class DeadLetterPageRequestTests
{
    private static readonly StorageTable Outbox = new("billing", "outbox");

    private static readonly Row[] Rows =
    [
        new(new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero), Guid.NewGuid()),
        new(new DateTimeOffset(2026, 12, 17, 9, 0, 1, TimeSpan.Zero), Guid.NewGuid()),
        new(new DateTimeOffset(2026, 12, 17, 9, 0, 2, TimeSpan.Zero), Guid.NewGuid()),
    ];

    [Fact]
    public void PageContinuation_OfAFullPage_ResumesAfterTheLastReturnedItem()
    {
        var first = Admit(after: null);
        Assert.Equal(3, first.MaxReadRows);
        Assert.Null(first.After);

        var (items, continuation) = first.Page(Rows);
        Assert.Equal(Rows[..2], items);
        Assert.NotNull(continuation);

        var second = Admit(after: continuation);
        Assert.Equal(
            new DeadLetterPosition(Rows[1].DeadLetteredAt, Rows[1].MessageId),
            second.After
        );
        Assert.Equal("review", second.FailureCode);

        var (last, end) = second.Page(Rows[2..]);
        Assert.Equal(Rows[2..], last);
        Assert.Null(end);
    }

    [Theory]
    [InlineData("store")]
    [InlineData("schema")]
    [InlineData("table")]
    [InlineData("lane")]
    [InlineData("code")]
    public void PageContinuation_FromAnotherQuery_IsRejected(string change)
    {
        string continuation = Admit(after: null).Page(Rows).NextCursor!;

        var rejection = Assert.Throws<ArgumentException>(() =>
            DeadLetterPageRequest.Admit(
                change == "store" ? "inbox" : "outbox",
                change switch
                {
                    "schema" => new StorageTable("sales", "outbox"),
                    "table" => new StorageTable("billing", "outbox_2"),
                    _ => Outbox,
                },
                [change == "lane" ? "billing.refunded" : "billing.invoiced"],
                new()
                {
                    PageSize = 2,
                    FailureCode = change == "code" ? "other" : "review",
                    After = continuation,
                }
            )
        );
        Assert.Equal("after", rejection.ParamName);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not base64!")]
    [InlineData("e30")]
    [InlineData("bnVsbA")]
    public void PageContinuation_Malformed_IsRejected(string continuation)
    {
        var rejection = Assert.Throws<ArgumentException>(() => Admit(continuation));
        Assert.Equal("after", rejection.ParamName);
    }

    // At a multiple of four the text is valid at any length, since JSON allows spaces after the
    // value. No text of 1,025 characters is valid base64, so the missing decoding error shows that
    // its length refused it.
    [Theory]
    [InlineData(1024, true)]
    [InlineData(1025, false)]
    [InlineData(1028, false)]
    public void PageContinuation_AtTheLengthLimitOrOver_IsAdmittedOnlyAtTheLimit(
        int length,
        bool admitted
    )
    {
        string continuation = Admit(after: null).Page(Rows).NextCursor!;
        string base64 = continuation.Replace('-', '+').Replace('_', '/');
        byte[] json = Convert.FromBase64String(base64.PadRight((base64.Length + 3) / 4 * 4, '='));
        byte[] padded = [.. json, .. Enumerable.Repeat((byte)' ', (length / 4 * 3) - json.Length)];
        string text = Convert
            .ToBase64String(padded)
            .Replace('+', '-')
            .Replace('/', '_')
            .PadRight(length, 'A');
        Assert.Equal(length, text.Length);

        if (admitted)
            Assert.Equal(Rows[1].MessageId, Admit(text).After!.Value.MessageId);
        else
            Assert.Null(
                Assert.Throws<ArgumentException>("after", () => Admit(text)).InnerException
            );
    }

    // A literal, not MaxPageSize: the documentation of the query says 100.
    [Fact]
    public void PageSize_OfOneHundred_IsAdmitted()
    {
        var request = DeadLetterPageRequest.Admit(
            "outbox",
            Outbox,
            ["billing.invoiced"],
            new() { PageSize = 100 }
        );

        Assert.Equal(100, request.PageSize);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    public void PageSize_BelowOneOrOverOneHundred_IsRejected(int pageSize)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            DeadLetterPageRequest.Admit(
                "outbox",
                Outbox,
                ["billing.invoiced"],
                new() { PageSize = pageSize }
            )
        );
    }

    [Theory]
    [InlineData(" ")]
    [InlineData(
        "a-code-longer-than-one-hundred-and-twenty-eight-characters-a-code-longer-than-one-hundred-and-twenty-eight-characters-xxxxxxxxxxxx"
    )]
    public void PageFailureCode_BlankOrTooLong_IsRejected(string code)
    {
        var rejection = Assert.Throws<ArgumentException>(() =>
            DeadLetterPageRequest.Admit(
                "outbox",
                Outbox,
                ["billing.invoiced"],
                new() { PageSize = 2, FailureCode = code }
            )
        );
        Assert.Equal("failureCode", rejection.ParamName);
    }

    [Fact]
    public void DeadLetterPosition_WithANonUtcOffset_IsCarriedAsTheSameInstantInUtc()
    {
        var local = new Row(
            new DateTimeOffset(2026, 12, 17, 11, 0, 0, TimeSpan.FromHours(2)),
            Guid.NewGuid()
        );
        string continuation = Admit(after: null).Page([local, local, local]).NextCursor!;

        var after = Admit(continuation).After!.Value;
        Assert.Equal(TimeSpan.Zero, after.DeadLetteredAt.Offset);
        Assert.Equal(local.DeadLetteredAt, after.DeadLetteredAt);
    }

    private static DeadLetterPageRequest Admit(string? after) =>
        DeadLetterPageRequest.Admit(
            "outbox",
            Outbox,
            ["billing.invoiced"],
            new()
            {
                PageSize = 2,
                FailureCode = "review",
                After = after,
            }
        );

    private sealed record Row(DateTimeOffset DeadLetteredAt, Guid MessageId) : IDeadLetter;
}
